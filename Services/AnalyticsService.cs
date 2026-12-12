
using MongoDB.Driver;
using ShopSphere.Api.Data;
using ShopSphere.Api.DTOs.Admin;
using ShopSphere.Api.Models;

namespace ShopSphere.Api.Services;

public class AnalyticsService
{
    private const int LowStockThreshold = 5;

    private readonly IMongoCollection<Order> _orders;
    private readonly IMongoCollection<Product> _products;

    public AnalyticsService(MongoDbContext context)
    {
        _orders = context.Database.GetCollection<Order>("Orders");
        _products = context.Database.GetCollection<Product>("Products");
    }

    public async Task<AdminAnalyticsResponse> GetDashboardAsync(
        DateTime fromUtc,
        DateTime toExclusiveUtc,
        CancellationToken cancellationToken = default)
    {
        var orderFilter =
            Builders<Order>.Filter.Gte(
                order => order.CreatedAtUtc, fromUtc)
            &
            Builders<Order>.Filter.Lt(
                order => order.CreatedAtUtc, toExclusiveUtc);

        var paidOrderFilter =
            Builders<Order>.Filter.Eq(
                order => order.PaymentStatus, "Paid")
            &
            Builders<Order>.Filter.Gte(
                order => order.PaidAtUtc, (DateTime?)fromUtc)
            &
            Builders<Order>.Filter.Lt(
                order => order.PaidAtUtc, (DateTime?)toExclusiveUtc);

        var ordersTask = _orders
            .Find(orderFilter)
            .SortByDescending(order => order.CreatedAtUtc)
            .ToListAsync(cancellationToken);

        var paidOrdersTask = _orders
            .Find(paidOrderFilter)
            .ToListAsync(cancellationToken);

        var productsTask = _products
            .Find(product => product.IsActive)
            .ToListAsync(cancellationToken);

        await Task.WhenAll(
            ordersTask,
            paidOrdersTask,
            productsTask);

        var orders = await ordersTask;
        var paidOrders = await paidOrdersTask;
        var activeProducts = await productsTask;

        var lowStockProducts = activeProducts
            .Where(product => product.StockQuantity <= LowStockThreshold)
            .OrderBy(product => product.StockQuantity)
            .Take(8)
            .Select(product => new LowStockProductDto
            {
                Id = product.Id ?? string.Empty,
                Name = product.Name,
                StockQuantity = product.StockQuantity,
                Price = product.Price
            })
            .ToList();

        var monthlyGroups = paidOrders
            .Where(order => order.PaidAtUtc.HasValue)
            .GroupBy(order => new DateTime(
                order.PaidAtUtc!.Value.Year,
                order.PaidAtUtc.Value.Month,
                1,
                0, 0, 0,
                DateTimeKind.Utc))
            .ToDictionary(
                group => group.Key,
                group => group.Sum(order => order.Total));

        var firstMonth = new DateTime(
            fromUtc.Year, fromUtc.Month, 1, 0, 0, 0,
            DateTimeKind.Utc);

        var lastDate = toExclusiveUtc.AddTicks(-1);

        var lastMonth = new DateTime(
            lastDate.Year, lastDate.Month, 1, 0, 0, 0,
            DateTimeKind.Utc);

        var monthlyRevenue = new List<MonthlyRevenueDto>();

        for (var month = firstMonth;
             month <= lastMonth;
             month = month.AddMonths(1))
        {
            monthlyGroups.TryGetValue(month, out var revenue);

            monthlyRevenue.Add(new MonthlyRevenueDto
            {
                Month = month.ToString("yyyy-MM"),
                Revenue = revenue
            });
        }

        var ordersByStatus = orders
            .GroupBy(order =>
                string.IsNullOrWhiteSpace(order.Status)
                    ? "Unknown"
                    : order.Status)
            .Select(group => new OrderStatusDto
            {
                Status = group.Key,
                Count = group.LongCount()
            })
            .OrderByDescending(item => item.Count)
            .ToList();

        var bestSellingProducts = paidOrders
            .SelectMany(order => order.Items)
            .GroupBy(item => new
            {
                item.ProductId,
                item.ProductName
            })
            .Select(group => new BestSellingProductDto
            {
                ProductId = group.Key.ProductId,
                ProductName = group.Key.ProductName,
                QuantitySold = group.Sum(item => (long)item.Quantity),
                Revenue = group.Sum(item => item.LineTotal)
            })
            .OrderByDescending(item => item.QuantitySold)
            .Take(5)
            .ToList();

        var recentOrders = orders
            .Take(8)
            .Select(order => new RecentOrderDto
            {
                Id = order.Id ?? string.Empty,
                CustomerName = order.CustomerName,
                Email = order.Email,
                Total = order.Total,
                Status = order.Status,
                PaymentStatus = order.PaymentStatus,
                CreatedAtUtc = order.CreatedAtUtc
            })
            .ToList();

        var customerCount = orders
            .Where(order => !string.IsNullOrWhiteSpace(order.UserId))
            .Select(order => order.UserId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .LongCount();

        return new AdminAnalyticsResponse
        {
            FromUtc = fromUtc,
            ToUtc = lastDate,

            TotalRevenue = paidOrders.Sum(order => order.Total),
            PaidOrderCount = paidOrders.LongCount(),
            CustomerCount = customerCount,

            ActiveProductCount = activeProducts.LongCount(),
            LowStockCount = activeProducts.LongCount(
                product => product.StockQuantity <= LowStockThreshold),

            InventoryValue = activeProducts.Sum(
                product => product.Price * product.StockQuantity),

            MonthlyRevenue = monthlyRevenue,
            OrdersByStatus = ordersByStatus,
            BestSellingProducts = bestSellingProducts,
            RecentOrders = recentOrders,
            LowStockProducts = lowStockProducts
        };
    }
}
