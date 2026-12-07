
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShopSphere.Api.Services;
using Stripe;

namespace ShopSphere.Api.Controllers;

[ApiController]
[Route("api/payments")]
public class PaymentsController : ControllerBase
{
    private readonly PaymentService _paymentService;
    private readonly IConfiguration _configuration;
    private readonly ILogger<PaymentsController> _logger;

    public PaymentsController(
        PaymentService paymentService,
        IConfiguration configuration,
        ILogger<PaymentsController> logger)
    {
        _paymentService = paymentService;
        _configuration = configuration;
        _logger = logger;
    }

    // =========================================================
    // CREATE STRIPE CHECKOUT SESSION
    // =========================================================

    [Authorize]
    [HttpPost("checkout-session/{orderId}")]
    public async Task<IActionResult> CreateCheckoutSession(
        string orderId)
    {
        var userId = User.FindFirstValue(
            ClaimTypes.NameIdentifier);

        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning(
                "Payment initialization failed: User ID missing.");

            return Unauthorized(new
            {
                message = "User authentication is required."
            });
        }

        try
        {
            _logger.LogInformation(
                "Creating Stripe Checkout Session for order {OrderId}",
                orderId);

            var session =
                await _paymentService.CreateCheckoutSessionAsync(
                    orderId,
                    userId,
                    HttpContext.RequestAborted);

            _logger.LogInformation(
                "Stripe Checkout Session created. OrderId={OrderId}, SessionId={SessionId}",
                orderId,
                session.Id);

            return Ok(new
            {
                sessionId = session.Id,
                url = session.Url
            });
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(
                ex,
                "Invalid payment request for order {OrderId}",
                orderId);

            return BadRequest(new
            {
                message = ex.Message
            });
        }
        catch (StripeException ex)
        {
            _logger.LogError(
                ex,
                "Stripe error creating Checkout Session for order {OrderId}",
                orderId);

            return StatusCode(502, new
            {
                message = "Unable to create Stripe Checkout Session.",
                error = ex.Message
            });
        }
        catch (OperationCanceledException)
            when (HttpContext.RequestAborted.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Payment request cancelled for order {OrderId}",
                orderId);

            return StatusCode(499);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Payment initialization failed for order {OrderId}",
                orderId);

            return StatusCode(500, new
            {
                message = "Payment initialization failed."
            });
        }
    }

    // =========================================================
    // STRIPE WEBHOOK
    // =========================================================

    [AllowAnonymous]
    [HttpPost("webhook")]
    public async Task<IActionResult> StripeWebhook()
    {
        var webhookSecret =
            _configuration["Stripe:WebhookSecret"];

        if (string.IsNullOrWhiteSpace(webhookSecret))
        {
            _logger.LogError(
                "Stripe webhook secret is missing.");

            return StatusCode(500);
        }

        string json;

        using (var reader = new StreamReader(Request.Body))
        {
            json = await reader.ReadToEndAsync(
                HttpContext.RequestAborted);
        }

        var signature =
            Request.Headers["Stripe-Signature"].FirstOrDefault();

        if (string.IsNullOrWhiteSpace(signature))
        {
            _logger.LogWarning(
                "Stripe webhook received without signature.");

            return BadRequest();
        }

        Event stripeEvent;

        try
        {
            stripeEvent = EventUtility.ConstructEvent(
                json,
                signature,
                webhookSecret,
                throwOnApiVersionMismatch: false);
        }
        catch (StripeException ex)
        {
            _logger.LogWarning(
                ex,
                "Invalid Stripe webhook signature.");

            return BadRequest();
        }

        _logger.LogInformation(
            "Stripe webhook received. EventId={EventId}, EventType={EventType}",
            stripeEvent.Id,
            stripeEvent.Type);

        try
        {
            // Process the complete Stripe event.
            // PaymentService handles MongoDB transactions
            // and duplicate event detection.

            var processed =
                await _paymentService.ProcessStripeEventAsync(
                    stripeEvent,
                    HttpContext.RequestAborted);

            if (!processed)
            {
                _logger.LogInformation(
                    "Duplicate Stripe event ignored. EventId={EventId}",
                    stripeEvent.Id);
            }
            else
            {
                _logger.LogInformation(
                    "Stripe event processed. EventId={EventId}, EventType={EventType}",
                    stripeEvent.Id,
                    stripeEvent.Type);
            }

            return Ok();
        }
        catch (OperationCanceledException)
            when (HttpContext.RequestAborted.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Stripe webhook processing cancelled. EventId={EventId}",
                stripeEvent.Id);

            return StatusCode(500);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Stripe webhook processing failed. EventId={EventId}",
                stripeEvent.Id);

            // Return 500 so Stripe retries the event.
            return StatusCode(500);
        }
    }
}
