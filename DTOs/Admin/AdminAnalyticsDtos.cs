
namespace ShopSphere.Api.DTOs.Admin;

public class AdminAnalyticsResponse
{
    public DateTime FromUtc { get; set; }
    public DateTime ToUtc { get; set; }

    public decimal TotalRevenue { get; set; }
    public long PaidOrderCount { get; set; }
    public long CustomerCount { get; set; }

    public long ActiveProductCount { get; set; }
    public long LowStockCount { get; set; }
    public decimal InventoryValue { get; set; }

    public List<MonthlyRevenueDto> MonthlyRevenue { get; set; } = [];
    public List<OrderStatusDto> OrdersByStatus { get; set; } = [];
    public List<BestSellingProductDto> BestSellingProducts { get; set; } = [];
    public List<RecentOrderDto> RecentOrders { get; set; } = [];
    public List<LowStockProductDto> LowStockProducts { get; set; } = [];
}

public class MonthlyRevenueDto
{
    public string Month { get; set; } = string.Empty;
    public decimal Revenue { get; set; }
}

public class OrderStatusDto
{
    public string Status { get; set; } = string.Empty;
    public long Count { get; set; }
}

public class BestSellingProductDto
{
    public string ProductId { get; set; } = string.Empty;
    public string ProductName { get; set; } = string.Empty;
    public long QuantitySold { get; set; }
    public decimal Revenue { get; set; }
}

public class RecentOrderDto
{
    public string Id { get; set; } = string.Empty;
    public string CustomerName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
}

public class LowStockProductDto
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int StockQuantity { get; set; }
    public decimal Price { get; set; }
}
