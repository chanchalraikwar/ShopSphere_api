
using MongoDB.Driver;
using ShopSphere.Api.Models;
using ShopSphere.Api.Data.Models;

namespace ShopSphere.Api.Data;

public class MongoDbInitializer
{
    private readonly IMongoCollection<ProcessedStripeEvent> _stripeEvents;
    private readonly IMongoCollection<EmailOutboxMessage> _emailOutbox;
    private readonly IMongoCollection<EmailDeliveryRecord> _emailDeliveries;

    public MongoDbInitializer(MongoDbContext context)
    {
        _stripeEvents = context.Database
            .GetCollection<ProcessedStripeEvent>("ProcessedStripeEvents");

        _emailOutbox = context.Database
            .GetCollection<EmailOutboxMessage>("EmailOutbox");

        _emailDeliveries = context.Database
            .GetCollection<EmailDeliveryRecord>("EmailDeliveryRecords");
    }

    public async Task EnsureIndexesAsync(
        CancellationToken cancellationToken = default)
    {
        // 1. Stripe event index
        // Prevents duplicate Stripe webhook processing.
        var stripeIndex = new CreateIndexModel<ProcessedStripeEvent>(
            Builders<ProcessedStripeEvent>.IndexKeys
                .Ascending(x => x.EventId),
            new CreateIndexOptions
            {
                Unique = true,
                Name = "ux_stripe_events_event_id"
            });

        await _stripeEvents.Indexes.CreateOneAsync(
            stripeIndex,
            cancellationToken: cancellationToken);

        // 2. Email outbox event index
        // Prevents duplicate email notification events.
        var eventIndex = new CreateIndexModel<EmailOutboxMessage>(
            Builders<EmailOutboxMessage>.IndexKeys
                .Ascending(x => x.EventId),
            new CreateIndexOptions
            {
                Unique = true,
                Name = "ux_email_outbox_event_id"
            });

        await _emailOutbox.Indexes.CreateOneAsync(
            eventIndex,
            cancellationToken: cancellationToken);

        // 3. Pending email index
        // Helps the background publisher find messages ready to publish.
        var pendingIndex = new CreateIndexModel<EmailOutboxMessage>(
            Builders<EmailOutboxMessage>.IndexKeys
                .Ascending(x => x.Status)
                .Ascending(x => x.NextAttemptAtUtc)
                .Ascending(x => x.CreatedAtUtc),
            new CreateIndexOptions
            {
                Name = "ix_email_outbox_pending"
            });

        await _emailOutbox.Indexes.CreateOneAsync(
            pendingIndex,
            cancellationToken: cancellationToken);

        // 4. Expired publishing lease index
        // Helps recover messages when a publisher stops unexpectedly.
        var lockedIndex = new CreateIndexModel<EmailOutboxMessage>(
            Builders<EmailOutboxMessage>.IndexKeys
                .Ascending(x => x.Status)
                .Ascending(x => x.LockedUntilUtc)
                .Ascending(x => x.CreatedAtUtc),
            new CreateIndexOptions
            {
                Name = "ix_email_outbox_locked"
            });

        await _emailOutbox.Indexes.CreateOneAsync(
            lockedIndex,
            cancellationToken: cancellationToken);

        // 5. Email delivery index
        // Prevents duplicate delivery records for the same message.
        var deliveryIndex = new CreateIndexModel<EmailDeliveryRecord>(
            Builders<EmailDeliveryRecord>.IndexKeys
                .Ascending(x => x.MessageId),
            new CreateIndexOptions
            {
                Unique = true,
                Name = "ux_email_delivery_message_id"
            });

        await _emailDeliveries.Indexes.CreateOneAsync(
            deliveryIndex,
            cancellationToken: cancellationToken);
    }
}
