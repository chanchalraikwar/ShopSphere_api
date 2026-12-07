
using StackExchange.Redis;

namespace ShopSphere.Api.Data;

public class RedisService : IDisposable
{
    private readonly IConnectionMultiplexer _redis;

    public RedisService(IConfiguration configuration)
    {
        var connectionString =
            configuration["Redis:ConnectionString"]
            ?? "localhost:6379";

        var options =
            ConfigurationOptions.Parse(connectionString);

        options.AbortOnConnectFail = false;
        options.ConnectRetry = 3;
        options.ConnectTimeout = 5000;
        options.AsyncTimeout = 5000;
        options.KeepAlive = 30;

        _redis = ConnectionMultiplexer.Connect(options);
    }

    public IDatabase Database => _redis.GetDatabase();

    public bool IsConnected => _redis.IsConnected;

    public void Dispose()
    {
        _redis.Dispose();
    }
}
