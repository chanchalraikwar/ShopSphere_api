
using MongoDB.Driver;
using ShopSphere.Api.Models;

namespace ShopSphere.Api.Data;

public class MongoDbInitializer
{
    private readonly IMongoCollection<ProcessedStripeEvent> _stripeEvents;

    public MongoDbInitializer(MongoDbContext context)
    {
        _stripeEvents = context.Database
            .GetCollection<ProcessedStripeEvent>("ProcessedStripeEvents");
    }

    public async Task EnsureIndexesAsync(
        CancellationToken cancellationToken = default)
    {
        var indexKeys = Builders<ProcessedStripeEvent>.IndexKeys
            .Ascending(x => x.EventId);

        var indexOptions = new CreateIndexOptions
        {
            Unique = true,
            Name = "ux_stripe_events_event_id"
        };

        var indexModel = new CreateIndexModel<ProcessedStripeEvent>(
            indexKeys,
            indexOptions);

        await _stripeEvents.Indexes.CreateOneAsync(
            indexModel,
            cancellationToken: cancellationToken);
    }
}
