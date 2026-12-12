
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShopSphere.Api.DTOs.Admin;
using ShopSphere.Api.Services;

namespace ShopSphere.Api.Controllers;

[ApiController]
[Route("api/admin/analytics")]
[Authorize(Roles = "Admin")]
public class AnalyticsController : ControllerBase
{
    private readonly AnalyticsService _analyticsService;

    public AnalyticsController(AnalyticsService analyticsService)
    {
        _analyticsService = analyticsService;
    }

    [HttpGet]
    [ProducesResponseType(typeof(AdminAnalyticsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<AdminAnalyticsResponse>> GetDashboard(
        [FromQuery] DateOnly? from,
        [FromQuery] DateOnly? to,
        CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        var fromDate = from ?? today.AddDays(-29);
        var toDate = to ?? today;

        if (fromDate > toDate)
        {
            return BadRequest(new
            {
                message = "The start date cannot be after the end date."
            });
        }

        if (toDate.DayNumber - fromDate.DayNumber > 365)
        {
            return BadRequest(new
            {
                message = "The selected date range cannot exceed 366 days."
            });
        }

        var fromUtc = DateTime.SpecifyKind(
            fromDate.ToDateTime(TimeOnly.MinValue),
            DateTimeKind.Utc);

        var toExclusiveUtc = DateTime.SpecifyKind(
            toDate.AddDays(1).ToDateTime(TimeOnly.MinValue),
            DateTimeKind.Utc);

        var result = await _analyticsService.GetDashboardAsync(
            fromUtc,
            toExclusiveUtc,
            cancellationToken);

        return Ok(result);
    }
}
