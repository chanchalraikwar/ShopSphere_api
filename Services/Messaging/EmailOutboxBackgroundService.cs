
using MongoDB.Driver;
using ShopSphere.Api.Data;
using ShopSphere.Api.Data.Models;
using ShopSphere.Api.Messaging;

namespace ShopSphere.Api.Services.Messaging;

public class EmailOutboxBackgroundService : BackgroundService
{
    private readonly IMongoCollection<EmailOutboxMessage> _outbox;
    private readonly RabbitMqPublisher _publisher;
    private readonly ILogger<EmailOutboxBackgroundService> _logger;

    public EmailOutboxBackgroundService(
        MongoDbContext context,
        RabbitMqPublisher publisher,
        ILogger<EmailOutboxBackgroundService> logger)
    {
        _outbox = context.Database
            .GetCollection<EmailOutboxMessage>("EmailOutbox");

        _publisher = publisher;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(
        CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "Email Outbox background worker started.");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var message = await ClaimNextMessageAsync(
                    stoppingToken);

                if (message is null)
                {
                    await Task.Delay(
                        TimeSpan.FromSeconds(3),
                        stoppingToken);

                    continue;
                }

                await PublishMessageAsync(
                    message,
                    stoppingToken);
            }
            catch (OperationCanceledException)
                when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Unexpected error in Email Outbox worker.");

                await Task.Delay(
                    TimeSpan.FromSeconds(5),
                    stoppingToken);
            }
        }

        _logger.LogInformation(
            "Email Outbox background worker stopped.");
    }

    private async Task<EmailOutboxMessage?> ClaimNextMessageAsync(
        CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var filterBuilder = Builders<EmailOutboxMessage>.Filter;

        var pendingFilter = filterBuilder.And(
            filterBuilder.Eq(x => x.Status, "Pending"),
            filterBuilder.Or(
                filterBuilder.Eq(
                    x => x.NextAttemptAtUtc,
                    (DateTime?)null),
                filterBuilder.Lte(
                    x => x.NextAttemptAtUtc,
                    now)));

        var expiredLeaseFilter = filterBuilder.And(
            filterBuilder.Eq(x => x.Status, "Publishing"),
            filterBuilder.Lte(
                x => x.LockedUntilUtc,
                now));

        var filter = filterBuilder.Or(
            pendingFilter,
            expiredLeaseFilter);

        var update = Builders<EmailOutboxMessage>.Update
            .Set(x => x.Status, "Publishing")
            .Set(x => x.LockedUntilUtc, now.AddMinutes(2));

        return await _outbox.FindOneAndUpdateAsync(
            filter,
            update,
            new FindOneAndUpdateOptions<EmailOutboxMessage>
            {
                ReturnDocument = ReturnDocument.After,
                Sort = Builders<EmailOutboxMessage>.Sort
                    .Ascending(x => x.CreatedAtUtc)
            },
            cancellationToken);
    }

    private async Task PublishMessageAsync(
        EmailOutboxMessage outboxMessage,
        CancellationToken cancellationToken)
    {
        try
        {
            var message = new OrderConfirmationMessage
            {
                MessageId = outboxMessage.EventId,
                OrderId = outboxMessage.OrderId,
                CustomerEmail = outboxMessage.CustomerEmail,
                CustomerName = outboxMessage.CustomerName,
                OrderTotal = outboxMessage.OrderTotal,
                Currency = outboxMessage.Currency,
                PaidAtUtc = outboxMessage.CreatedAtUtc
            };

            await _publisher.PublishAsync(
                message,
                cancellationToken);

            var update = Builders<EmailOutboxMessage>.Update
                .Set(x => x.Status, "Published")
                .Set(x => x.PublishedAtUtc, DateTime.UtcNow)
                .Set(x => x.LockedUntilUtc, (DateTime?)null)
                .Set(x => x.LastError, (string?)null);

            await _outbox.UpdateOneAsync(
                x => x.Id == outboxMessage.Id &&
                     x.Status == "Publishing",
                update,
                cancellationToken: cancellationToken);

            _logger.LogInformation(
                "Outbox message published. OrderId={OrderId}, EventId={EventId}",
                outboxMessage.OrderId,
                outboxMessage.EventId);
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var retryCount = outboxMessage.RetryCount + 1;

            // Exponential backoff, capped at 15 minutes.
            var delaySeconds = Math.Min(
                15 * 60,
                Math.Pow(2, Math.Min(retryCount, 10)));

            var nextAttempt = DateTime.UtcNow.AddSeconds(
                delaySeconds);

            var update = Builders<EmailOutboxMessage>.Update
                .Set(x => x.Status, "Pending")
                .Set(x => x.NextAttemptAtUtc, nextAttempt)
                .Set(x => x.LockedUntilUtc, (DateTime?)null)
                .Set(x => x.LastError, ex.Message)
                .Inc(x => x.RetryCount, 1);

            await _outbox.UpdateOneAsync(
                x => x.Id == outboxMessage.Id &&
                     x.Status == "Publishing",
                update,
                cancellationToken: cancellationToken);

            _logger.LogError(
                ex,
                "Failed to publish email notification. OrderId={OrderId}, Retry={RetryCount}, NextAttempt={NextAttempt}",
                outboxMessage.OrderId,
                retryCount,
                nextAttempt);
        }
    }
}
