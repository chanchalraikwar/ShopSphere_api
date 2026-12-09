
using MongoDB.Driver;
using ShopSphere.Api.Data;
using ShopSphere.Api.Data.Models;
using ShopSphere.Api.Models;
using Stripe;
using Stripe.Checkout;
using ShopProduct = ShopSphere.Api.Models.Product;

namespace ShopSphere.Api.Services;

public class PaymentService
{
    private readonly IMongoClient _client;
    private readonly IMongoCollection<Order> _orders;
    private readonly IMongoCollection<ShopProduct> _products;
    private readonly IMongoCollection<ProcessedStripeEvent> _stripeEvents;
    private readonly IMongoCollection<EmailOutboxMessage> _emailOutbox;
    private readonly IStripeClient _stripeClient;
    private readonly IConfiguration _configuration;

    public PaymentService(
        MongoDbContext context,
        IStripeClient stripeClient,
        IConfiguration configuration)
    {
        _client = context.Client;

        _orders = context.Database.GetCollection<Order>("Orders");
        _products = context.Database.GetCollection<ShopProduct>("Products");

        _stripeEvents =
            context.Database.GetCollection<ProcessedStripeEvent>(
                "ProcessedStripeEvents");

        _emailOutbox =
            context.Database.GetCollection<EmailOutboxMessage>(
                "EmailOutbox");

        _stripeClient = stripeClient;
        _configuration = configuration;
    }

    // =========================================================
    // CREATE CHECKOUT SESSION
    // =========================================================

    public async Task<Session> CreateCheckoutSessionAsync(
        string orderId,
        string userId,
        CancellationToken cancellationToken = default)
    {
        var order = await _orders
            .Find(x => x.Id == orderId && x.UserId == userId)
            .FirstOrDefaultAsync(cancellationToken);

        if (order is null)
            throw new InvalidOperationException("Order not found.");

        if (order.PaymentStatus == "Paid")
            throw new InvalidOperationException("This order is already paid.");

        if (order.PaymentStatus != "Pending" ||
            order.Status != "PendingPayment")
        {
            throw new InvalidOperationException(
                "This order is not available for payment.");
        }

        var sessionService = new SessionService(_stripeClient);

        if (!string.IsNullOrWhiteSpace(order.StripeCheckoutSessionId))
        {
            try
            {
                var previousSession = await sessionService.GetAsync(
                    order.StripeCheckoutSessionId,
                    cancellationToken: cancellationToken);

                if (previousSession.Status == "open")
                {
                    await sessionService.ExpireAsync(
                        previousSession.Id,
                        cancellationToken: cancellationToken);
                }
            }
            catch (StripeException)
            {
                // A stale session should not prevent a new payment attempt.
            }
        }

        var amountInCents = decimal.ToInt64(
            decimal.Round(
                order.Total * 100m,
                0,
                MidpointRounding.AwayFromZero));

        if (amountInCents <= 0)
            throw new InvalidOperationException("Invalid order total.");

        var frontendUrl = _configuration["Frontend:BaseUrl"]
            ?? throw new InvalidOperationException(
                "Frontend:BaseUrl is missing.");

        var options = new SessionCreateOptions
        {
            Mode = "payment",

            AllowedPaymentMethodTypes = new List<string>
            {
                "card"
            },

            CustomerEmail = order.Email,

            SuccessUrl =
                $"{frontendUrl}/order-confirmation/{order.Id}" +
                "?session_id={CHECKOUT_SESSION_ID}",

            CancelUrl =
                $"{frontendUrl}/order-confirmation/{order.Id}" +
                "?payment=cancelled",

            ClientReferenceId = order.Id,

            Metadata = new Dictionary<string, string>
            {
                ["orderId"] = order.Id!,
                ["userId"] = userId
            },

            LineItems = new List<SessionLineItemOptions>
            {
                new()
                {
                    Quantity = 1,

                    PriceData = new SessionLineItemPriceDataOptions
                    {
                        Currency = "cad",
                        UnitAmount = amountInCents,

                        ProductData =
                            new SessionLineItemPriceDataProductDataOptions
                            {
                                Name = $"ShopSphere Order {order.Id}"
                            }
                    }
                }
            }
        };

        var session = await sessionService.CreateAsync(
            options,
            cancellationToken: cancellationToken);

        var update = Builders<Order>.Update
            .Set(x => x.StripeCheckoutSessionId, session.Id);

        var result = await _orders.UpdateOneAsync(
            x => x.Id == order.Id &&
                 x.UserId == userId &&
                 x.PaymentStatus == "Pending" &&
                 x.Status == "PendingPayment",
            update,
            cancellationToken: cancellationToken);

        if (result.ModifiedCount != 1)
        {
            await sessionService.ExpireAsync(
                session.Id,
                cancellationToken: cancellationToken);

            throw new InvalidOperationException(
                "The order changed while payment was being prepared.");
        }

        return session;
    }

    // =========================================================
    // PROCESS STRIPE WEBHOOK - IDEMPOTENT
    // =========================================================

    public async Task<bool> ProcessStripeEventAsync(
        Event stripeEvent,
        CancellationToken cancellationToken = default)
    {
        var stripeEventId = stripeEvent.Id;

        if (string.IsNullOrWhiteSpace(stripeEventId))
        {
            throw new InvalidOperationException(
                "Stripe event ID is missing.");
        }

        try
        {
            using var mongoSession = await _client.StartSessionAsync(
                cancellationToken: cancellationToken);

            return await mongoSession.WithTransactionAsync(
                async (transaction, transactionToken) =>
                {
                    // Record the Stripe event in the same transaction
                    // as the order update and email outbox insertion.
                    await _stripeEvents.InsertOneAsync(
                        transaction,
                        new ProcessedStripeEvent
                        {
                            EventId = stripeEventId,
                            EventType = stripeEvent.Type,
                            ProcessedAtUtc = DateTime.UtcNow
                        },
                        cancellationToken: transactionToken);

                    if (stripeEvent.Data.Object is not Session session)
                        return true;

                    switch (stripeEvent.Type)
                    {
                        case "checkout.session.completed":
                        case "checkout.session.async_payment_succeeded":

                            await ProcessPaymentSuccessfulAsync(
                                transaction,
                                session,
                                stripeEventId,
                                stripeEvent.Type,
                                transactionToken);

                            break;

                        case "checkout.session.expired":

                            await ProcessCheckoutExpiredAsync(
                                transaction,
                                session,
                                transactionToken);

                            break;

                        default:
                            // Unsupported event types are recorded too.
                            break;
                    }

                    return true;
                },
                cancellationToken: cancellationToken);
        }
        catch (MongoWriteException ex)
            when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            // The Stripe event was already committed.
            return false;
        }
    }

    // =========================================================
    // PAYMENT SUCCESS + TRANSACTIONAL EMAIL OUTBOX
    // =========================================================

    private async Task ProcessPaymentSuccessfulAsync(
        IClientSessionHandle transaction,
        Session session,
        string stripeEventId,
        string stripeEventType,
        CancellationToken cancellationToken)
    {
        // A completed Checkout Session can still be unpaid when an
        // asynchronous payment method is used.
        if (session.Mode != "payment" ||
            session.Status != "complete" ||
            session.PaymentStatus != "paid")
        {
            return;
        }

        if (session.AmountTotal is null ||
            !string.Equals(
                session.Currency,
                "cad",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Stripe payment amount or currency is invalid.");
        }

        var (orderId, userId) = GetOrderMetadata(session);

        var order = await _orders
            .Find(
                transaction,
                x => x.Id == orderId &&
                     x.StripeCheckoutSessionId == session.Id)
            .FirstOrDefaultAsync(cancellationToken);

        if (order is null)
        {
            throw new InvalidOperationException(
                "The order or its Stripe Checkout Session could not be found.");
        }

        if (!string.Equals(order.UserId, userId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Stripe payment user does not match the order owner.");
        }

        var expectedAmount = decimal.ToInt64(
            decimal.Round(
                order.Total * 100m,
                0,
                MidpointRounding.AwayFromZero));

        if (session.AmountTotal.Value != expectedAmount)
        {
            throw new InvalidOperationException(
                "Stripe payment amount does not match the order.");
        }

        // A second success event for an already-paid order must not
        // create another confirmation email.
        if (order.PaymentStatus == "Paid")
            return;

        if (order.PaymentStatus != "Pending" ||
            order.Status != "PendingPayment")
        {
            throw new InvalidOperationException(
                "The order is no longer eligible for payment.");
        }

        if (string.IsNullOrWhiteSpace(order.Email))
        {
            throw new InvalidOperationException(
                "The order does not have a customer email address.");
        }

        var paidAtUtc = DateTime.UtcNow;

        // 1. Mark the order as paid.
        var update = Builders<Order>.Update
            .Set(x => x.PaymentStatus, "Paid")
            .Set(x => x.Status, "Processing")
            .Set(x => x.StripePaymentIntentId, session.PaymentIntentId)
            .Set(x => x.PaidAtUtc, paidAtUtc)
            .Set(x => x.UpdatedAtUtc, paidAtUtc);

        var result = await _orders.UpdateOneAsync(
            transaction,
            x => x.Id == orderId &&
                 x.StripeCheckoutSessionId == session.Id &&
                 x.PaymentStatus == "Pending" &&
                 x.Status == "PendingPayment",
            update,
            cancellationToken: cancellationToken);

        if (result.ModifiedCount != 1)
        {
            throw new InvalidOperationException(
                "The order changed while payment was being processed.");
        }

        // 2. Insert the email notification into MongoDB.
        // This is part of the SAME transaction as the order update.
        var outboxMessage = new EmailOutboxMessage
        {
            EventId = stripeEventId,
            EventType = stripeEventType,

            OrderId = orderId,
            CustomerEmail = order.Email,
            CustomerName = order.CustomerName,

            OrderTotal = order.Total,
            Currency = "CAD",

            CreatedAtUtc = paidAtUtc,
            Status = "Pending",
            RetryCount = 0
        };

        await _emailOutbox.InsertOneAsync(
            transaction,
            outboxMessage,
            cancellationToken: cancellationToken);
    }

    // =========================================================
    // CHECKOUT EXPIRED - RESTORE INVENTORY
    // =========================================================

    private async Task ProcessCheckoutExpiredAsync(
        IClientSessionHandle transaction,
        Session session,
        CancellationToken cancellationToken)
    {
        if (session.Status != "expired")
            return;

        var (orderId, userId) = GetOrderMetadata(session);

        var order = await _orders
            .Find(
                transaction,
                x => x.Id == orderId &&
                     x.StripeCheckoutSessionId == session.Id)
            .FirstOrDefaultAsync(cancellationToken);

        if (order is null)
        {
            throw new InvalidOperationException(
                "The expired Stripe Checkout Session has no matching order.");
        }

        if (!string.Equals(order.UserId, userId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Stripe event user does not match the order owner.");
        }

        // Never restore stock for a paid order.
        if (order.PaymentStatus == "Paid")
            return;

        // A previously expired order has already restored its stock.
        if (order.PaymentStatus == "Expired")
            return;

        if (order.PaymentStatus != "Pending" ||
            order.Status != "PendingPayment")
        {
            throw new InvalidOperationException(
                "The order is not eligible for expiration.");
        }

        var update = Builders<Order>.Update
            .Set(x => x.PaymentStatus, "Expired")
            .Set(x => x.Status, "Cancelled")
            .Set(x => x.UpdatedAtUtc, DateTime.UtcNow);

        var result = await _orders.UpdateOneAsync(
            transaction,
            x => x.Id == orderId &&
                 x.StripeCheckoutSessionId == session.Id &&
                 x.PaymentStatus == "Pending" &&
                 x.Status == "PendingPayment",
            update,
            cancellationToken: cancellationToken);

        if (result.ModifiedCount != 1)
        {
            throw new InvalidOperationException(
                "The order changed while expiration was being processed.");
        }

        // Restore inventory in the same transaction as the order update.
        foreach (var item in order.Items)
        {
            var stockResult = await _products.UpdateOneAsync(
                transaction,
                x => x.Id == item.ProductId,
                Builders<ShopProduct>.Update
                    .Inc(x => x.StockQuantity, item.Quantity)
                    .Set(x => x.UpdatedAt, DateTime.UtcNow),
                cancellationToken: cancellationToken);

            if (stockResult.ModifiedCount != 1)
            {
                throw new InvalidOperationException(
                    $"Unable to restore inventory for product {item.ProductId}.");
            }
        }
    }

    // =========================================================
    // METADATA VALIDATION
    // =========================================================

    private static (string OrderId, string UserId) GetOrderMetadata(
        Session session)
    {
        if (session.Metadata is null ||
            !session.Metadata.TryGetValue("orderId", out var orderId) ||
            string.IsNullOrWhiteSpace(orderId) ||
            !session.Metadata.TryGetValue("userId", out var userId) ||
            string.IsNullOrWhiteSpace(userId))
        {
            throw new InvalidOperationException(
                "Stripe Checkout Session metadata is missing.");
        }

        return (orderId, userId);
    }
}
