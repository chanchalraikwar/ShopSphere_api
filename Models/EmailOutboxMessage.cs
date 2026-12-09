
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace ShopSphere.Api.Data.Models;

public class EmailOutboxMessage
{
    [BsonId]
    [BsonRepresentation(BsonType.ObjectId)]
    public string? Id { get; set; }

    public string EventId { get; set; } = string.Empty;

    public string EventType { get; set; } = string.Empty;

    public string OrderId { get; set; } = string.Empty;

    public string CustomerEmail { get; set; } = string.Empty;

    public string CustomerName { get; set; } = string.Empty;

    public decimal OrderTotal { get; set; }

    public string Currency { get; set; } = "CAD";

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public DateTime? PublishedAtUtc { get; set; }

    public DateTime? NextAttemptAtUtc { get; set; }

    public DateTime? LockedUntilUtc { get; set; }

    public int RetryCount { get; set; }

    public string Status { get; set; } = "Pending";

    public string? LastError { get; set; }
}
