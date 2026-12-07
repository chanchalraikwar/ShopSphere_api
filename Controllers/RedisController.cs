
using Microsoft.AspNetCore.Mvc;
using ShopSphere.Api.Data;

namespace ShopSphere.Api.Controllers;

[ApiController]
[Route("api/redis")]
public class RedisController : ControllerBase
{
    private readonly RedisService _redisService;

    public RedisController(RedisService redisService)
    {
        _redisService = redisService;
    }

    [HttpGet("test")]
    public async Task<IActionResult> TestRedis()
    {
        try
        {
            var database = _redisService.Database;

            await database.StringSetAsync(
                "shopsphere:test",
                "Redis connection successful!"
            );

            var result = await database.StringGetAsync(
                "shopsphere:test"
            );

            return Ok(new
            {
                status = "Connected",
                message = result.ToString()
            });
        }
        catch (Exception ex)
        {
            return StatusCode(500, new
            {
                status = "Failed",
                message = ex.Message
            });
        }
    }
}
