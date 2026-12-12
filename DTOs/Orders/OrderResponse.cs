
namespace ShopSphere.Api.DTOs.Orders;

public class OrderResponse
{
    public string Id { get; set; } = string.Empty;

    public string CustomerName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;

    public ShippingAddressResponse ShippingAddress { get; set; } = new();

    public List<OrderItemResponse> Items { get; set; } = [];

    public decimal Subtotal { get; set; }
    public decimal ShippingCost { get; set; }
    public decimal Tax { get; set; }
    public decimal Total { get; set; }

    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;

    // Refund and cancellation details
    public string? StripeRefundId { get; set; }
    public DateTime? RefundedAtUtc { get; set; }
    public string? CancellationReason { get; set; }
    public DateTime? CancellationStartedAtUtc { get; set; }

    public DateTime CreatedAtUtc { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
}

public class ShippingAddressResponse
{
    public string FullName { get; set; } = string.Empty;
    public string Phone { get; set; } = string.Empty;
    public string Address { get; set; } = string.Empty;
    public string City { get; set; } = string.Empty;
    public string Province { get; set; } = string.Empty;
    public string PostalCode { get; set; } = string.Empty;
    public string Country { get; set; } = string.Empty;
}

public class OrderItemResponse
{
    public string ProductId { get; set; } = string.Empty;
    public string ProductName { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Quantity { get; set; }
    public decimal LineTotal { get; set; }
}
