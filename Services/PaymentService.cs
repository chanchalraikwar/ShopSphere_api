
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
    // ADMIN: CANCEL ORDER
    // =========================================================

    public async Task<Order> CancelOrderAsync(
        string orderId,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        if (!MongoDB.Bson.ObjectId.TryParse(orderId, out _))
            throw new InvalidOperationException("Invalid order ID.");

        var order = await _orders
            .Find(x => x.Id == orderId)
            .FirstOrDefaultAsync(cancellationToken);

        if (order is null)
            throw new InvalidOperationException("Order not found.");

        if (order.Status == "Cancelled")
            throw new InvalidOperationException(
                "This order has already been cancelled.");

        if (order.Status == "Shipped" ||
            order.Status == "Delivered")
        {
            throw new InvalidOperationException(
                "Orders that have been shipped or delivered cannot be cancelled.");
        }

        var cancellationReason = string.IsNullOrWhiteSpace(reason)
            ? "Cancelled by administrator."
            : reason.Trim();

        // Case 1: Unpaid order.
        // Expire an open Checkout Session before cancelling the order.
        if (order.Status == "PendingPayment" &&
            order.PaymentStatus == "Pending")
        {
            return await CancelUnpaidOrderAsync(
                order,
                cancellationReason,
                cancellationToken);
        }

        // Case 2: Paid order being processed.
        // A retry is allowed when the previous refund attempt was interrupted.
        if ((order.Status == "Processing" &&
             order.PaymentStatus == "Paid") ||
            (order.Status == "CancellationPending" &&
             order.PaymentStatus == "Paid"))
        {
            return await CancelPaidOrderAsync(
                order,
                cancellationReason,
                cancellationToken);
        }

        throw new InvalidOperationException(
            $"This order cannot be cancelled. Current status: " +
            $"{order.Status}, payment status: {order.PaymentStatus}.");
    }

    private async Task<Order> CancelUnpaidOrderAsync(
        Order order,
        string reason,
        CancellationToken cancellationToken)
    {
        // If Stripe has a Checkout Session, make sure it cannot still
        // be used to complete payment.
        if (!string.IsNullOrWhiteSpace(order.StripeCheckoutSessionId))
        {
            var sessionService = new SessionService(_stripeClient);

            Session stripeSession;

            try
            {
                stripeSession = await sessionService.GetAsync(
                    order.StripeCheckoutSessionId,
                    cancellationToken: cancellationToken);
            }
            catch (StripeException)
            {
                throw new InvalidOperationException(
                    "Unable to verify the Stripe Checkout Session. " +
                    "The order was not cancelled. Please retry.");
            }

            if (stripeSession.Status == "complete" &&
                stripeSession.PaymentStatus == "paid")
            {
                throw new InvalidOperationException(
                    "Payment has already completed. Refresh the order " +
                    "and retry after payment processing finishes.");
            }

            if (stripeSession.Status == "complete")
            {
                throw new InvalidOperationException(
                    "The payment session is complete but payment is not " +
                    "confirmed. The order cannot be cancelled yet.");
            }

            if (stripeSession.Status == "open")
            {
                try
                {
                    await sessionService.ExpireAsync(
                        stripeSession.Id,
                        cancellationToken: cancellationToken);
                }
                catch (StripeException)
                {
                    throw new InvalidOperationException(
                        "Unable to expire the Stripe Checkout Session. " +
                        "The order was not cancelled. Please retry.");
                }
            }
        }

        using var session = await _client.StartSessionAsync(
            cancellationToken: cancellationToken);

        return await session.WithTransactionAsync(
            async (transaction, transactionToken) =>
            {
                var currentOrder = await _orders
                    .Find(
                        transaction,
                        x => x.Id == order.Id)
                    .FirstOrDefaultAsync(transactionToken);

                if (currentOrder is null)
                    throw new InvalidOperationException("Order not found.");

                if (currentOrder.Status == "Cancelled")
                    throw new InvalidOperationException(
                        "This order has already been cancelled.");

                if (currentOrder.Status != "PendingPayment" ||
                    currentOrder.PaymentStatus != "Pending")
                {
                    throw new InvalidOperationException(
                        "The order changed while cancellation was being processed. " +
                        "Refresh and try again.");
                }

                var now = DateTime.UtcNow;

                var update = Builders<Order>.Update
                    .Set(x => x.Status, "Cancelled")
                    .Set(x => x.PaymentStatus, "Cancelled")
                    .Set(x => x.CancellationReason, reason)
                    .Set(x => x.CancellationStartedAtUtc, now)
                    .Set(x => x.UpdatedAtUtc, now);

                var result = await _orders.UpdateOneAsync(
                    transaction,
                    x => x.Id == order.Id &&
                         x.Status == "PendingPayment" &&
                         x.PaymentStatus == "Pending",
                    update,
                    cancellationToken: transactionToken);

                if (result.ModifiedCount != 1)
                {
                    throw new InvalidOperationException(
                        "The order changed during cancellation. Refresh and try again.");
                }

                await RestoreInventoryAsync(
                    transaction,
                    currentOrder,
                    transactionToken);

                return await _orders
                    .Find(transaction, x => x.Id == order.Id)
                    .FirstOrDefaultAsync(transactionToken)
                    ?? throw new InvalidOperationException(
                        "Unable to retrieve the cancelled order.");
            },
            cancellationToken: cancellationToken);
    }

    private async Task<Order> CancelPaidOrderAsync(
        Order order,
        string reason,
        CancellationToken cancellationToken)
    {
        // Reserve the cancellation before calling Stripe.
        // This prevents shipping or another cancellation from racing
        // with the refund request.
        if (order.Status == "Processing" &&
            order.PaymentStatus == "Paid")
        {
            var now = DateTime.UtcNow;

            var reserveUpdate = Builders<Order>.Update
                .Set(x => x.Status, "CancellationPending")
                .Set(x => x.CancellationReason, reason)
                .Set(x => x.CancellationStartedAtUtc, now)
                .Set(x => x.UpdatedAtUtc, now);

            var reserveResult = await _orders.UpdateOneAsync(
                x => x.Id == order.Id &&
                     x.Status == "Processing" &&
                     x.PaymentStatus == "Paid",
                reserveUpdate,
                cancellationToken: cancellationToken);

            if (reserveResult.ModifiedCount != 1)
            {
                throw new InvalidOperationException(
                    "The order changed while cancellation was being started. " +
                    "Refresh and try again.");
            }
        }

        var currentOrder = await _orders
            .Find(x => x.Id == order.Id)
            .FirstOrDefaultAsync(cancellationToken);

        if (currentOrder is null)
            throw new InvalidOperationException("Order not found.");

        if (currentOrder.Status != "CancellationPending" ||
            currentOrder.PaymentStatus != "Paid")
        {
            throw new InvalidOperationException(
                "The order is not awaiting cancellation.");
        }

        if (string.IsNullOrWhiteSpace(currentOrder.StripePaymentIntentId))
        {
            throw new InvalidOperationException(
                "The Stripe Payment Intent is missing. " +
                "The refund cannot be processed automatically.");
        }

        // The same idempotency key is used for every retry.
        // Stripe therefore will not create multiple refunds for this order.
        var refundService = new RefundService(_stripeClient);

        var refundOptions = new RefundCreateOptions
        {
            PaymentIntent = currentOrder.StripePaymentIntentId
        };

        var requestOptions = new RequestOptions
        {
            IdempotencyKey = $"shopsphere-order-cancel-{currentOrder.Id}"
        };

        Refund refund;

        try
        {
            refund = await refundService.CreateAsync(
                refundOptions,
                requestOptions,
                cancellationToken);
        }
        catch (StripeException)
        {
            // Keep CancellationPending. An administrator can retry.
            // The same idempotency key protects against duplicate refunds.
            throw new InvalidOperationException(
                "Stripe could not complete the refund request. " +
                "The order remains pending cancellation. " +
                "Please retry the cancellation.");
        }

        if (string.IsNullOrWhiteSpace(refund.Id))
        {
            throw new InvalidOperationException(
                "Stripe did not return a refund ID. " +
                "The order remains pending cancellation.");
        }

        if (refund.Status == "succeeded")
        {
            return await FinalizeRefundAsync(
                currentOrder.Id!,
                refund.Id,
                cancellationToken);
        }

        // Stripe can return a pending refund. Save its ID so the
        // operation can be reconciled without restoring stock prematurely.
        if (refund.Status == "pending" ||
            refund.Status == "requires_action")
        {
            await _orders.UpdateOneAsync(
                x => x.Id == currentOrder.Id &&
                     x.Status == "CancellationPending" &&
                     x.PaymentStatus == "Paid",
                Builders<Order>.Update
                    .Set(x => x.StripeRefundId, refund.Id)
                    .Set(x => x.UpdatedAtUtc, DateTime.UtcNow),
                cancellationToken: cancellationToken);

            return await _orders
                .Find(x => x.Id == currentOrder.Id)
                .FirstOrDefaultAsync(cancellationToken)
                ?? throw new InvalidOperationException(
                    "Unable to retrieve the order after the refund request.");
        }

        throw new InvalidOperationException(
            $"Stripe refund was not successful. Refund status: {refund.Status}. " +
            "The order remains pending cancellation.");
    }

    private async Task<Order> FinalizeRefundAsync(
        string orderId,
        string refundId,
        CancellationToken cancellationToken)
    {
        using var session = await _client.StartSessionAsync(
            cancellationToken: cancellationToken);

        return await session.WithTransactionAsync(
            async (transaction, transactionToken) =>
            {
                var order = await _orders
                    .Find(transaction, x => x.Id == orderId)
                    .FirstOrDefaultAsync(transactionToken);

                if (order is null)
                    throw new InvalidOperationException("Order not found.");

                // A completed refund must never restore stock twice.
                if (order.Status == "Cancelled" &&
                    order.PaymentStatus == "Refunded")
                {
                    return order;
                }

                if (order.Status != "CancellationPending" ||
                    order.PaymentStatus != "Paid")
                {
                    throw new InvalidOperationException(
                        "The order is not in the expected refund state.");
                }

                var now = DateTime.UtcNow;

                var update = Builders<Order>.Update
                    .Set(x => x.Status, "Cancelled")
                    .Set(x => x.PaymentStatus, "Refunded")
                    .Set(x => x.StripeRefundId, refundId)
                    .Set(x => x.RefundedAtUtc, now)
                    .Set(x => x.UpdatedAtUtc, now);

                var result = await _orders.UpdateOneAsync(
                    transaction,
                    x => x.Id == orderId &&
                         x.Status == "CancellationPending" &&
                         x.PaymentStatus == "Paid",
                    update,
                    cancellationToken: transactionToken);

                if (result.ModifiedCount != 1)
                {
                    throw new InvalidOperationException(
                        "The order changed while the refund was being finalized.");
                }

                await RestoreInventoryAsync(
                    transaction,
                    order,
                    transactionToken);

                return await _orders
                    .Find(transaction, x => x.Id == orderId)
                    .FirstOrDefaultAsync(transactionToken)
                    ?? throw new InvalidOperationException(
                        "Unable to retrieve the refunded order.");
            },
            cancellationToken: cancellationToken);
    }

    // Restore each product's inventory only inside the transaction
    // that successfully changes the order to its final cancelled state.
    private async Task RestoreInventoryAsync(
        IClientSessionHandle transaction,
        Order order,
        CancellationToken cancellationToken)
    {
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

        if (order.PaymentStatus == "Paid")
            return;

        if (order.PaymentStatus == "Expired")
            return;

        if (order.PaymentStatus == "Cancelled" ||
            order.Status == "Cancelled")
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

        await RestoreInventoryAsync(
            transaction,
            order,
            cancellationToken);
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
