using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShopSphere.Api.DTOs;
using ShopSphere.Api.Services;

namespace ShopSphere.Api.Controllers;

[ApiController]
[Route("api/contact")]
public class ContactController : ControllerBase
{
    private readonly ContactEmailService _emailService;
    private readonly ILogger<ContactController> _logger;

    public ContactController(
        ContactEmailService emailService,
        ILogger<ContactController> logger)
    {
        _emailService = emailService;
        _logger = logger;
    }

    [AllowAnonymous]
    [HttpPost]
    [RequestSizeLimit(16 * 1024)]
    public async Task<IActionResult> SendMessage(
        [FromBody] ContactMessageRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            await _emailService.SendAsync(
                request,
                cancellationToken);

            return Ok(new
            {
                success = true,
                message = "Thank you for contacting ShopSphere. Your message has been sent successfully."
            });
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError(ex, "Contact email service is not configured.");

            return StatusCode(503, new
            {
                success = false,
                message = "Contact service is temporarily unavailable."
            });
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "Failed to send ShopSphere contact email.");

            return StatusCode(502, new
            {
                success = false,
                message = "We could not send your message. Please try again later."
            });
        }
        catch (TaskCanceledException ex)
            when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Contact email request timed out.");

            return StatusCode(504, new
            {
                success = false,
                message = "The email service took too long to respond. Please try again."
            });
        }
    }
}