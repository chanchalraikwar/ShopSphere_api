

using MongoDB.Driver;

namespace ShopSphere.Api.Data;

public class MongoDbContext
{
    public IMongoClient Client { get; }

    public IMongoDatabase Database { get; }

    public MongoDbContext(IConfiguration configuration)
    {
        var connectionString =
            configuration["MongoDb:ConnectionString"]
            ?? throw new InvalidOperationException(
                "MongoDB connection string is missing.");

        var databaseName =
            configuration["MongoDb:DatabaseName"]
            ?? throw new InvalidOperationException(
                "MongoDB database name is missing.");

        Client = new MongoClient(connectionString);
        Database = Client.GetDatabase(databaseName);
    }
}
