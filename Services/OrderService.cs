
using System.Text.RegularExpressions;
using MongoDB.Bson;
using MongoDB.Driver;
using ShopSphere.Api.Data;
using ShopSphere.Api.DTOs.Orders;
using ShopSphere.Api.Models;

namespace ShopSphere.Api.Services;

public class OrderService
{
    private readonly IMongoClient _client;
    private readonly IMongoCollection<Order> _orders;
    private readonly IMongoCollection<Product> _products;

    public OrderService(MongoDbContext context)
    {
        _client = context.Client;
        _orders = context.Database.GetCollection<Order>("Orders");
        _products = context.Database.GetCollection<Product>("Products");
    }

    public async Task<Order> CreateOrderAsync(
        string userId,
        CreateOrderRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            throw new InvalidOperationException(
                "Authenticated user ID is missing.");

        if (request is null ||
            request.ShippingAddress is null ||
            request.Items is null ||
            request.Items.Count == 0)
        {
            throw new InvalidOperationException(
                "Invalid order request.");
        }

        var requestedItems = request.Items
            .GroupBy(item =>
            {
                if (!ObjectId.TryParse(item.ProductId, out var objectId))
                    throw new InvalidOperationException(
                        "One or more product IDs are invalid.");

                return objectId.ToString();
            })
            .Select(group => new
            {
                ProductId = group.Key,
                Quantity = group.Sum(item => (long)item.Quantity)
            })
            .ToList();

        if (requestedItems.Any(item =>
            item.Quantity < 1 || item.Quantity > 100))
        {
            throw new InvalidOperationException(
                "Each product quantity must be between 1 and 100.");
        }

        var address = request.ShippingAddress;

        if (string.IsNullOrWhiteSpace(address.FullName) ||
            string.IsNullOrWhiteSpace(address.Email) ||
            string.IsNullOrWhiteSpace(address.Address) ||
            string.IsNullOrWhiteSpace(address.City) ||
            string.IsNullOrWhiteSpace(address.PostalCode))
        {
            throw new InvalidOperationException(
                "Shipping address is incomplete.");
        }

        using var session = await _client.StartSessionAsync(
            cancellationToken: cancellationToken);

        return await session.WithTransactionAsync(
            async (transactionSession, transactionCancellationToken) =>
            {
                var orderItems = new List<OrderItem>();
                decimal subtotal = 0;

                foreach (var requested in requestedItems)
                {
                    var quantity = (int)requested.Quantity;

                    var stockFilter =
                        Builders<Product>.Filter.Eq(
                            product => product.Id,
                            requested.ProductId)
                        &
                        Builders<Product>.Filter.Eq(
                            product => product.IsActive,
                            true)
                        &
                        Builders<Product>.Filter.Gte(
                            product => product.StockQuantity,
                            quantity);

                    var stockUpdate =
                        Builders<Product>.Update
                            .Inc(
                                product => product.StockQuantity,
                                -quantity)
                            .Set(
                                product => product.UpdatedAt,
                                DateTime.UtcNow);

                    var updatedProduct =
                        await _products.FindOneAndUpdateAsync(
                            transactionSession,
                            stockFilter,
                            stockUpdate,
                            new FindOneAndUpdateOptions<Product>
                            {
                                ReturnDocument = ReturnDocument.After
                            },
                            transactionCancellationToken);

                    if (updatedProduct is null)
                    {
                        var existingProduct = await _products
                            .Find(
                                transactionSession,
                                product => product.Id == requested.ProductId)
                            .FirstOrDefaultAsync(
                                transactionCancellationToken);

                        if (existingProduct is null)
                            throw new InvalidOperationException(
                                "One or more products could not be found.");

                        if (!existingProduct.IsActive)
                            throw new InvalidOperationException(
                                $"{existingProduct.Name} is currently unavailable.");

                        throw new InvalidOperationException(
                            $"Insufficient stock for {existingProduct.Name}. " +
                            $"Available quantity: {existingProduct.StockQuantity}.");
                    }

                    var lineTotal = updatedProduct.Price * quantity;

                    orderItems.Add(new OrderItem
                    {
                        ProductId = updatedProduct.Id!,
                        ProductName = updatedProduct.Name,
                        UnitPrice = updatedProduct.Price,
                        Quantity = quantity,
                        LineTotal = lineTotal
                    });

                    subtotal += lineTotal;
                }

                decimal shippingCost = 0;
                decimal tax = 0;

                var order = new Order
                {
                    UserId = userId,
                    CustomerName = address.FullName,
                    Email = address.Email,

                    ShippingAddress = new ShippingAddress
                    {
                        FullName = address.FullName,
                        Phone = address.Phone,
                        Address = address.Address,
                        City = address.City,
                        Province = address.Province,
                        PostalCode = address.PostalCode,
                        Country = address.Country
                    },

                    Items = orderItems,
                    Subtotal = subtotal,
                    ShippingCost = shippingCost,
                    Tax = tax,
                    Total = subtotal + shippingCost + tax,

                    Status = "PendingPayment",
                    PaymentStatus = "Pending",
                    CreatedAtUtc = DateTime.UtcNow
                };

                await _orders.InsertOneAsync(
                    transactionSession,
                    order,
                    cancellationToken: transactionCancellationToken);

                return order;
            },
            cancellationToken: cancellationToken);
    }

    public async Task<(List<Order> Orders, long TotalCount)>
        GetMyOrdersAsync(
            string userId,
            int page = 1,
            int pageSize = 10,
            CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            throw new InvalidOperationException(
                "Authenticated user ID is missing.");

        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var filter = Builders<Order>.Filter.Eq(
            order => order.UserId,
            userId);

        return await GetOrdersPageAsync(
            filter, page, pageSize, cancellationToken);
    }

    public async Task<Order?> GetOrderAsync(
        string orderId,
        string userId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId) ||
            !ObjectId.TryParse(orderId, out _))
            return null;

        var filter =
            Builders<Order>.Filter.Eq(order => order.Id, orderId)
            &
            Builders<Order>.Filter.Eq(order => order.UserId, userId);

        return await _orders
            .Find(filter)
            .FirstOrDefaultAsync(cancellationToken);
    }

    // ADMIN: Get an order by ID without customer ownership filtering.
    // Access must be restricted by the Admin-authorized controller endpoint.
    public async Task<Order?> GetAdminOrderAsync(
        string orderId,
        CancellationToken cancellationToken = default)
    {
        if (!ObjectId.TryParse(orderId, out _))
            return null;

        return await _orders
            .Find(order => order.Id == orderId)
            .FirstOrDefaultAsync(cancellationToken);
    }

    // ADMIN: Get all orders with pagination.
    public async Task<(List<Order> Orders, long TotalCount)>
        GetAllOrdersAsync(
            int page = 1,
            int pageSize = 10,
            CancellationToken cancellationToken = default)
    {
        var filter = Builders<Order>.Filter.Empty;

        return await GetOrdersPageAsync(
            filter, page, pageSize, cancellationToken);
    }

    // ADMIN: Search by order ID or customer email.
    public async Task<(List<Order> Orders, long TotalCount)>
        SearchOrdersAsync(
            string searchTerm,
            int page = 1,
            int pageSize = 10,
            CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(searchTerm))
            throw new InvalidOperationException(
                "Please provide an order ID or customer email.");

        searchTerm = searchTerm.Trim();

        var filters = new List<FilterDefinition<Order>>
        {
            Builders<Order>.Filter.Regex(
                order => order.Email,
                new BsonRegularExpression(
                    Regex.Escape(searchTerm),
                    "i"))
        };

        if (ObjectId.TryParse(searchTerm, out _))
        {
            filters.Add(
                Builders<Order>.Filter.Eq(
                    order => order.Id,
                    searchTerm));
        }

        var filter = Builders<Order>.Filter.Or(filters);

        return await GetOrdersPageAsync(
            filter, page, pageSize, cancellationToken);
    }

    // ADMIN: Move a paid order through its fulfillment lifecycle.
    public async Task<Order?> UpdateOrderStatusAsync(
        string orderId,
        string requestedStatus,
        CancellationToken cancellationToken = default)
    {
        if (!ObjectId.TryParse(orderId, out _))
            return null;

        var targetStatus = requestedStatus.Trim().ToLowerInvariant() switch
        {
            "shipped" => "Shipped",
            "delivered" => "Delivered",
            _ => throw new InvalidOperationException(
                "Only Shipped and Delivered are supported admin updates.")
        };

        var order = await _orders
            .Find(o => o.Id == orderId)
            .FirstOrDefaultAsync(cancellationToken);

        if (order is null)
            return null;

        if (string.Equals(
            order.Status,
            targetStatus,
            StringComparison.OrdinalIgnoreCase))
        {
            return order;
        }

        if (!string.Equals(
            order.PaymentStatus,
            "Paid",
            StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "An order must be paid before its status can be updated.");
        }

        var validTransition =
            (order.Status == "Processing" && targetStatus == "Shipped") ||
            (order.Status == "Shipped" && targetStatus == "Delivered");

        if (!validTransition)
        {
            throw new InvalidOperationException(
                $"Invalid order status transition: {order.Status} to {targetStatus}.");
        }

        var filter =
            Builders<Order>.Filter.Eq(o => o.Id, orderId)
            &
            Builders<Order>.Filter.Eq(o => o.Status, order.Status)
            &
            Builders<Order>.Filter.Eq(o => o.PaymentStatus, "Paid");

        var update = Builders<Order>.Update
            .Set(o => o.Status, targetStatus)
            .Set(o => o.UpdatedAtUtc, DateTime.UtcNow);

        var updatedOrder = await _orders.FindOneAndUpdateAsync(
            filter,
            update,
            new FindOneAndUpdateOptions<Order>
            {
                ReturnDocument = ReturnDocument.After
            },
            cancellationToken);

        if (updatedOrder is null)
        {
            throw new InvalidOperationException(
                "The order was changed by another request. Refresh and try again.");
        }

        return updatedOrder;
    }

    private async Task<(List<Order> Orders, long TotalCount)>
        GetOrdersPageAsync(
            FilterDefinition<Order> filter,
            int page,
            int pageSize,
            CancellationToken cancellationToken)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var totalCount = await _orders.CountDocumentsAsync(
            filter,
            cancellationToken: cancellationToken);

        var orders = await _orders
            .Find(filter)
            .SortByDescending(order => order.CreatedAtUtc)
            .Skip((page - 1) * pageSize)
            .Limit(pageSize)
            .ToListAsync(cancellationToken);

        return (orders, totalCount);
    }
}
