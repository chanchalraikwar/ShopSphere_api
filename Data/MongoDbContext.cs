
using MongoDB.Driver;

namespace ShopSphere.Api.Data;

public class MongoDbContext
{
    public IMongoClient Client { get; }

    public IMongoDatabase Database { get; }

    public MongoDbContext(IConfiguration configuration)
    {
        // Read MongoDB configuration from appsettings.json
        // or environment variables (Render).
        var connectionString =
            configuration["MongoDb:ConnectionString"];

        var databaseName =
            configuration["MongoDb:DatabaseName"];

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                "MongoDb:ConnectionString is missing. " +
                "Configure MongoDb__ConnectionString in environment variables.");
        }

        if (string.IsNullOrWhiteSpace(databaseName))
        {
            throw new InvalidOperationException(
                "MongoDb:DatabaseName is missing. " +
                "Configure MongoDb__DatabaseName in environment variables.");
        }

        // Create MongoDB client
        Client = new MongoClient(connectionString);

        // Connect to the configured database
        Database = Client.GetDatabase(databaseName);
    }
}
