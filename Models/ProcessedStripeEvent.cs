using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace ShopSphere.Api.Models;

public class ProcessedStripeEvent
{
    [BsonId]
    [BsonRepresentation(BsonType.ObjectId)]
    public string? Id { get; set; }

    public string EventId { get; set; } = string.Empty;

    public string EventType { get; set; } = string.Empty;

    public DateTime ProcessedAtUtc { get; set; }
        = DateTime.UtcNow;
}