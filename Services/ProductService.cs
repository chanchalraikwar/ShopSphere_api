
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using MongoDB.Bson;
using MongoDB.Driver;
using StackExchange.Redis;

using ShopSphere.Api.Data;
using ShopSphere.Api.DTOs;
using ShopSphere.Api.Models;

namespace ShopSphere.Api.Services;

public class ProductService
{
    private readonly IMongoCollection<Product> _products;
    private readonly RedisService _redisService;

    private const string CacheVersionKey =
        "shopsphere:products:version";

    private static readonly TimeSpan CacheDuration =
        TimeSpan.FromMinutes(5);

    public ProductService(
        MongoDbContext context,
        RedisService redisService)
    {
        _products = context.Database
            .GetCollection<Product>("Products");

        _redisService = redisService;
    }

    // GET ALL PRODUCTS WITH REDIS CACHING

    public async Task<(List<Product> Items, long Total)> GetProductsAsync(
        string? search,
        string? category,
        decimal? minPrice,
        decimal? maxPrice,
        string? sortBy,
        int page,
        int pageSize)
    {
        var version = await GetCacheVersionAsync();

        var cacheKey = BuildProductListCacheKey(
            version,
            search,
            category,
            minPrice,
            maxPrice,
            sortBy,
            page,
            pageSize);

        // 1. Check Redis cache
        try
        {
            var cachedData = await _redisService.Database
                .StringGetAsync(cacheKey);

            if (!cachedData.IsNull)
            {
                var cachedResult =
                    JsonSerializer.Deserialize<ProductListCacheEntry>(
                        cachedData.ToString());

                if (cachedResult != null)
            {
                 Console.WriteLine("REDIS CACHE HIT: Product list");

            return (
                    cachedResult.Items,
                    cachedResult.Total
                 );
}
            }
        }
        catch (RedisException)
        {
            // Redis unavailable: continue with MongoDB.
        }
        catch (JsonException)
        {
            // Invalid cache data: continue with MongoDB.
        }

        // 2. Cache miss: query MongoDB

        var builder = Builders<Product>.Filter;

        var filter = builder.Eq(
            p => p.IsActive,
            true);

        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = new BsonRegularExpression(
                System.Text.RegularExpressions.Regex.Escape(search),
                "i");

            filter &= builder.Regex(
                p => p.Name,
                pattern);
        }

        if (!string.IsNullOrWhiteSpace(category))
        {
            filter &= builder.Regex(
                p => p.Category,
                new BsonRegularExpression(
                    $"^{System.Text.RegularExpressions.Regex.Escape(category)}$",
                    "i"));
        }

        if (minPrice.HasValue)
            filter &= builder.Gte(
                p => p.Price,
                minPrice.Value);

        if (maxPrice.HasValue)
            filter &= builder.Lte(
                p => p.Price,
                maxPrice.Value);

        var sort = sortBy?.ToLowerInvariant() switch
        {
            "price-asc" =>
                Builders<Product>.Sort.Ascending(p => p.Price),

            "price-desc" =>
                Builders<Product>.Sort.Descending(p => p.Price),

            "name" =>
                Builders<Product>.Sort.Ascending(p => p.Name),

            "newest" =>
                Builders<Product>.Sort.Descending(p => p.CreatedAt),

            _ =>
                Builders<Product>.Sort.Descending(p => p.CreatedAt)
        };
        Console.WriteLine("REDIS CACHE MISS: Querying MongoDB");
        var total = await _products.CountDocumentsAsync(filter);

        var items = await _products
            .Find(filter)
            .Sort(sort)
            .Skip((page - 1) * pageSize)
            .Limit(pageSize)
            .ToListAsync();

        // 3. Save MongoDB result in Redis

        var cacheEntry = new ProductListCacheEntry
        {
            Items = items,
            Total = total
        };

        try
        {
            await _redisService.Database.StringSetAsync(
                cacheKey,
                JsonSerializer.Serialize(cacheEntry),
                CacheDuration);
        }
        catch (RedisException)
        {
            // Return MongoDB result even if caching fails.
        }

        return (items, total);
    }

    // GET PRODUCT BY ID WITH REDIS CACHING

    public async Task<Product?> GetByIdAsync(string id)
    {
        if (!ObjectId.TryParse(id, out _))
            return null;

        var version = await GetCacheVersionAsync();

        var cacheKey =
            $"shopsphere:products:v{version}:product:{id}";

        // Check Redis first
        try
        {
            var cachedData = await _redisService.Database
                .StringGetAsync(cacheKey);

            if (!cachedData.IsNull)
            {
                var cachedProduct =
                    JsonSerializer.Deserialize<Product>(
                        cachedData.ToString());

                if (cachedProduct != null)
                    return cachedProduct;
            }
        }
        catch (RedisException)
        {
            // Continue with MongoDB.
        }
        catch (JsonException)
        {
            // Invalid cache data: continue with MongoDB.
        }

        // Cache miss: query MongoDB
        var product = await _products
            .Find(p => p.Id == id && p.IsActive)
            .FirstOrDefaultAsync();

        if (product != null)
        {
            try
            {
                await _redisService.Database.StringSetAsync(
                    cacheKey,
                    JsonSerializer.Serialize(product),
                    CacheDuration);
            }
            catch (RedisException)
            {
                // Return MongoDB result.
            }
        }

        return product;
    }

    // CREATE PRODUCT

    public async Task<Product> CreateAsync(CreateProductDto dto)
    {
        var product = new Product
        {
            Name = dto.Name.Trim(),
            Description = dto.Description,
            Price = dto.Price,
            Category = dto.Category.Trim(),
            ImageUrl = dto.ImageUrl,
            StockQuantity = dto.StockQuantity,
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        };

        await _products.InsertOneAsync(product);

        await InvalidateProductCacheAsync();

        return product;
    }

    // UPDATE PRODUCT

    public async Task<Product?> UpdateAsync(
        string id,
        UpdateProductDto dto)
    {
        if (!ObjectId.TryParse(id, out _))
            return null;

        var product = await _products
            .Find(p => p.Id == id)
            .FirstOrDefaultAsync();

        if (product == null)
            return null;

        product.Name = dto.Name.Trim();
        product.Description = dto.Description;
        product.Price = dto.Price;
        product.Category = dto.Category.Trim();
        product.ImageUrl = dto.ImageUrl;
        product.StockQuantity = dto.StockQuantity;
        product.IsActive = dto.IsActive;
        product.UpdatedAt = DateTime.UtcNow;

        await _products.ReplaceOneAsync(
            p => p.Id == id,
            product);

        await InvalidateProductCacheAsync();

        return product;
    }

    // DELETE PRODUCT (SOFT DELETE)

    public async Task<bool> DeleteAsync(string id)
    {
        if (!ObjectId.TryParse(id, out _))
            return false;

        var update = Builders<Product>.Update
            .Set(p => p.IsActive, false)
            .Set(p => p.UpdatedAt, DateTime.UtcNow);

        var result = await _products.UpdateOneAsync(
            p => p.Id == id,
            update);

        if (result.ModifiedCount > 0)
        {
            await InvalidateProductCacheAsync();
        }

        return result.ModifiedCount > 0;
    }

    // GET CACHE VERSION

    private async Task<string> GetCacheVersionAsync()
    {
        try
        {
            var version = await _redisService.Database
                .StringGetAsync(CacheVersionKey);

            return version.IsNull ? "0" : version.ToString();
        }
        catch (RedisException)
        {
            return "0";
        }
    }

    // INVALIDATE ALL PRODUCT CACHE ENTRIES

    private async Task InvalidateProductCacheAsync()
    {
        try
        {
            await _redisService.Database
                .StringIncrementAsync(CacheVersionKey);
        }
        catch (RedisException)
        {
            // MongoDB operation has succeeded.
            // Existing cache entries will expire after five minutes.
        }
    }

    // GENERATE UNIQUE CACHE KEY FOR EACH QUERY

    private static string BuildProductListCacheKey(
        string version,
        string? search,
        string? category,
        decimal? minPrice,
        decimal? maxPrice,
        string? sortBy,
        int page,
        int pageSize)
    {
        var parameters = JsonSerializer.Serialize(new
        {
            Search = search?.Trim().ToUpperInvariant(),
            Category = category?.Trim().ToUpperInvariant(),
            MinPrice = minPrice,
            MaxPrice = maxPrice,
            SortBy = sortBy?.Trim().ToLowerInvariant(),
            Page = page,
            PageSize = pageSize
        });

        var hash = Convert.ToHexString(
            SHA256.HashData(
                Encoding.UTF8.GetBytes(parameters)));

        return $"shopsphere:products:v{version}:list:{hash}";
    }

    // CACHE MODEL

    private sealed class ProductListCacheEntry
    {
        public ProductListCacheEntry()
        {
        }

        public List<Product> Items { get; set; } = [];

        public long Total { get; set; }
    }
    
}
