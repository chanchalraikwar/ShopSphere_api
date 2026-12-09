namespace ShopSphere.Api.Messaging;

public class OrderConfirmationMessage
{
    public string MessageId { get; set; } = string.Empty;
    public string OrderId { get; set; } = string.Empty;
    public string CustomerEmail { get; set; } = string.Empty;
    public string CustomerName { get; set; } = string.Empty;
    public decimal OrderTotal { get; set; }
    public string Currency { get; set; } = "CAD";
    public DateTime PaidAtUtc { get; set; }
}