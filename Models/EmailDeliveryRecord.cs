
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace ShopSphere.Api.Data.Models;

public class EmailDeliveryRecord
{
    [BsonId]
    [BsonRepresentation(BsonType.ObjectId)]
    public string? Id { get; set; }

    public string MessageId { get; set; } = string.Empty;

    public string OrderId { get; set; } = string.Empty;

    public string RecipientEmail { get; set; } = string.Empty;

    public string Status { get; set; } = "Sent";

    public DateTime SentAtUtc { get; set; } = DateTime.UtcNow;
}
