
using System.Threading;
using StackExchange.Redis;
using ShopSphere.Api.Data;

namespace ShopSphere.Api.Middleware;

public class RedisRateLimitingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly RedisService _redis;
    private readonly ILogger<RedisRateLimitingMiddleware> _logger;

    private const int RedisRetryCooldownSeconds = 15;

    private long _redisUnavailableUntilUtcTicks;

    private const string Script = """
        local key = KEYS[1]
        local now = tonumber(ARGV[1])
        local window = tonumber(ARGV[2])
        local limit = tonumber(ARGV[3])
        local member = ARGV[4]

        redis.call('ZREMRANGEBYSCORE', key, '-inf', now - window)

        local count = redis.call('ZCARD', key)

        if count >= limit then
            local oldest = redis.call('ZRANGE', key, 0, 0, 'WITHSCORES')
            local retry = window

            if oldest[2] then
                retry = math.max(1, window - (now - tonumber(oldest[2])))
            end

            return {0, count, retry}
        end

        redis.call('ZADD', key, now, member)
        redis.call('PEXPIRE', key, window)

        return {1, count + 1, window}
        """;

    public RedisRateLimitingMiddleware(
        RequestDelegate next,
        RedisService redis,
        ILogger<RedisRateLimitingMiddleware> logger)
    {
        _next = next;
        _redis = redis;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var policy = GetPolicy(context);

        if (policy == null)
        {
            await _next(context);
            return;
        }

        // Skip Redis temporarily after a connection failure.
        if (IsRedisCoolingDown())
        {
            await _next(context);
            return;
        }

        // Check connection state before executing Redis commands.
        if (!_redis.IsConnected)
        {
            MarkRedisUnavailable();

            _logger.LogWarning(
                "Redis is disconnected. Temporarily bypassing rate limiting.");

            await _next(context);
            return;
        }

        var (name, limit) = policy.Value;
        var window = TimeSpan.FromMinutes(1);

        var ip = context.Connection.RemoteIpAddress?.ToString()
            ?? "unknown";

        var key = $"shopsphere:ratelimit:{name}:{ip}";

        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var windowMs = (long)window.TotalMilliseconds;

            var result = (RedisResult[])await _redis.Database
                .ScriptEvaluateAsync(
                    Script,
                    new RedisKey[] { key },
                    new RedisValue[]
                    {
                        now,
                        windowMs,
                        limit,
                        Guid.NewGuid().ToString("N")
                    });

            var allowed = (long)result[0] == 1;
            var count = (long)result[1];
            var retryMs = (long)result[2];

            // Redis is responding successfully.
            Interlocked.Exchange(
                ref _redisUnavailableUntilUtcTicks,
                0);

            context.Response.Headers["X-RateLimit-Limit"] =
                limit.ToString();

            context.Response.Headers["X-RateLimit-Remaining"] =
                Math.Max(0, limit - count).ToString();

            if (!allowed)
            {
                var retrySeconds = Math.Max(
                    1,
                    (int)Math.Ceiling(retryMs / 1000d));

                context.Response.Headers["Retry-After"] =
                    retrySeconds.ToString();

                context.Response.StatusCode =
                    StatusCodes.Status429TooManyRequests;

                await context.Response.WriteAsJsonAsync(new
                {
                    type = "https://httpstatuses.com/429",
                    title = "Too many requests",
                    status = 429,
                    detail = $"Please retry after {retrySeconds} seconds."
                });

                return;
            }
        }
        catch (RedisException ex)
        {
            MarkRedisUnavailable();

            _logger.LogWarning(
                ex,
                "Redis rate limiter unavailable. Bypassing Redis for {Seconds} seconds.",
                RedisRetryCooldownSeconds);
        }

        // Fail open: keep the API available if Redis is unavailable.
        await _next(context);
    }

    private void MarkRedisUnavailable()
    {
        var retryAt = DateTime.UtcNow
            .AddSeconds(RedisRetryCooldownSeconds)
            .Ticks;

        Interlocked.Exchange(
            ref _redisUnavailableUntilUtcTicks,
            retryAt);
    }

    private bool IsRedisCoolingDown()
    {
        return Interlocked.Read(
                   ref _redisUnavailableUntilUtcTicks)
               > DateTime.UtcNow.Ticks;
    }

    private static (string Name, int Limit)? GetPolicy(
        HttpContext context)
    {
        var path = context.Request.Path;
        var method = context.Request.Method;

        if (path.Equals("/api/auth/login") &&
            HttpMethods.IsPost(method))
            return ("auth-login", 10);

        if (path.Equals("/api/auth/register") &&
            HttpMethods.IsPost(method))
            return ("auth-register", 5);

        if (path.Equals("/api/products") ||
            path.StartsWithSegments("/api/products"))
        {
            if (HttpMethods.IsGet(method))
                return ("products-read", 120);

            if (HttpMethods.IsPost(method) ||
                HttpMethods.IsPut(method) ||
                HttpMethods.IsDelete(method))
                return ("products-write", 30);
        }

        return null;
    }
}
