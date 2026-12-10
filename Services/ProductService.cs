
using System.Diagnostics;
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
    private readonly ILogger<ProductService> _logger;

    private const string CacheVersionKey =
        "shopsphere:products:version";

    private static readonly TimeSpan CacheDuration =
        TimeSpan.FromMinutes(5);

    private static readonly TimeSpan RedisOperationTimeout =
        TimeSpan.FromMilliseconds(500);

    public ProductService(
        MongoDbContext context,
        RedisService redisService,
        ILogger<ProductService> logger)
    {
        _products = context.Database
            .GetCollection<Product>("Products");

        _redisService = redisService;
        _logger = logger;
    }

    // GET ALL PRODUCTS WITH REDIS CACHING
    public async Task<(List<Product> Items, long Total)> GetProductsAsync(
        string? search,
        string? category,
        decimal? minPrice,
        decimal? maxPrice,
        string? sortBy,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var requestTimer = Stopwatch.StartNew();

        var version = "0";
        var canUseRedis = _redisService.IsConnected;

        var cacheKey = BuildProductListCacheKey(
            version,
            search,
            category,
            minPrice,
            maxPrice,
            sortBy,
            page,
            pageSize);

        // 1. Check Redis cache only when connected.
        if (canUseRedis)
        {
            var cacheTimer = Stopwatch.StartNew();

            try
            {
                var cachedVersion = await _redisService.Database
                    .StringGetAsync(CacheVersionKey)
                    .WaitAsync(
                        RedisOperationTimeout,
                        cancellationToken);

                version = cachedVersion.IsNull
                    ? "0"
                    : cachedVersion.ToString();

                cacheKey = BuildProductListCacheKey(
                    version,
                    search,
                    category,
                    minPrice,
                    maxPrice,
                    sortBy,
                    page,
                    pageSize);

                var cachedData = await _redisService.Database
                    .StringGetAsync(cacheKey)
                    .WaitAsync(
                        RedisOperationTimeout,
                        cancellationToken);

                if (!cachedData.IsNull)
                {
                    var cachedResult =
                        JsonSerializer.Deserialize<ProductListCacheEntry>(
                            cachedData.ToString());

                    if (cachedResult != null)
                    {
                        _logger.LogInformation(
                            "REDIS CACHE HIT. Duration={ElapsedMs}ms",
                            cacheTimer.ElapsedMilliseconds);

                        return (
                            cachedResult.Items,
                            cachedResult.Total);
                    }
                }

                _logger.LogInformation(
                    "REDIS CACHE MISS. Duration={ElapsedMs}ms",
                    cacheTimer.ElapsedMilliseconds);
            }
            catch (Exception ex) when (
                ex is RedisException or
                TimeoutException or
                JsonException)
            {
                canUseRedis = false;

                _logger.LogWarning(
                    ex,
                    "Redis cache lookup failed. Continuing with MongoDB.");
            }
        }
        else
        {
            _logger.LogWarning(
                "Redis is disconnected. Skipping product cache.");
        }

        // 2. Build MongoDB filter.
        var builder = Builders<Product>.Filter;

        var filter = builder.Eq(
            p => p.IsActive,
            true);

        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = new BsonRegularExpression(
                System.Text.RegularExpressions.Regex.Escape(search.Trim()),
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
                    $"^{System.Text.RegularExpressions.Regex.Escape(category.Trim())}$",
                    "i"));
        }

        if (minPrice.HasValue)
        {
            filter &= builder.Gte(
                p => p.Price,
                minPrice.Value);
        }

        if (maxPrice.HasValue)
        {
            filter &= builder.Lte(
                p => p.Price,
                maxPrice.Value);
        }

        // 3. Sorting.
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

        // Avoid integer overflow when calculating pagination offset.
        var skip = (int)Math.Min(
            ((long)page - 1) * pageSize,
            int.MaxValue);

        // 4. Execute MongoDB operations concurrently.
        var mongoTimer = Stopwatch.StartNew();

        var countTask = _products.CountDocumentsAsync(
            filter,
            cancellationToken: cancellationToken);

        var productsTask = _products
            .Find(filter)
            .Sort(sort)
            .Skip(skip)
            .Limit(pageSize)
            .ToListAsync(cancellationToken);

        await Task.WhenAll(countTask, productsTask);

        var total = await countTask;
        var items = await productsTask;

        mongoTimer.Stop();

        _logger.LogInformation(
            "MongoDB product query completed. Count={Total}, Returned={Returned}, Duration={ElapsedMs}ms",
            total,
            items.Count,
            mongoTimer.ElapsedMilliseconds);

        // 5. Save the result in Redis.
        if (canUseRedis && _redisService.IsConnected)
        {
            try
            {
                var cacheEntry = new ProductListCacheEntry
                {
                    Items = items,
                    Total = total
                };

                await _redisService.Database
                    .StringSetAsync(
                        cacheKey,
                        JsonSerializer.Serialize(cacheEntry),
                        CacheDuration)
                    .WaitAsync(
                        RedisOperationTimeout,
                        cancellationToken);
            }
            catch (Exception ex) when (
                ex is RedisException or TimeoutException)
            {
                _logger.LogWarning(
                    ex,
                    "Could not cache product list in Redis.");
            }
        }

        _logger.LogInformation(
            "GetProductsAsync completed. TotalDuration={ElapsedMs}ms",
            requestTimer.ElapsedMilliseconds);

        return (items, total);
    }

    // GET PRODUCT BY ID WITH REDIS CACHING
    public async Task<Product?> GetByIdAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        if (!ObjectId.TryParse(id, out _))
            return null;

        var version = "0";
        var canUseRedis = _redisService.IsConnected;

        var cacheKey = $"shopsphere:products:v{version}:product:{id}";

        if (canUseRedis)
        {
            try
            {
                var cachedVersion = await _redisService.Database
                    .StringGetAsync(CacheVersionKey)
                    .WaitAsync(
                        RedisOperationTimeout,
                        cancellationToken);

                version = cachedVersion.IsNull
                    ? "0"
                    : cachedVersion.ToString();

                cacheKey = $"shopsphere:products:v{version}:product:{id}";

                var cachedData = await _redisService.Database
                    .StringGetAsync(cacheKey)
                    .WaitAsync(
                        RedisOperationTimeout,
                        cancellationToken);

                if (!cachedData.IsNull)
                {
                    var cachedProduct =
                        JsonSerializer.Deserialize<Product>(
                            cachedData.ToString());

                    if (cachedProduct != null)
                        return cachedProduct;
                }
            }
            catch (Exception ex) when (
                ex is RedisException or
                TimeoutException or
                JsonException)
            {
                canUseRedis = false;

                _logger.LogWarning(
                    ex,
                    "Redis product lookup failed. Using MongoDB.");
            }
        }

        // MongoDB fallback.
        var product = await _products
            .Find(p => p.Id == id && p.IsActive)
            .FirstOrDefaultAsync(cancellationToken);

        if (product != null &&
            canUseRedis &&
            _redisService.IsConnected)
        {
            try
            {
                await _redisService.Database
                    .StringSetAsync(
                        cacheKey,
                        JsonSerializer.Serialize(product),
                        CacheDuration)
                    .WaitAsync(
                        RedisOperationTimeout,
                        cancellationToken);
            }
            catch (Exception ex) when (
                ex is RedisException or TimeoutException)
            {
                _logger.LogWarning(
                    ex,
                    "Could not cache individual product.");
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

    // INVALIDATE PRODUCT CACHE
    private async Task InvalidateProductCacheAsync()
    {
        if (!_redisService.IsConnected)
            return;

        try
        {
            await _redisService.Database
                .StringIncrementAsync(CacheVersionKey)
                .WaitAsync(RedisOperationTimeout);
        }
        catch (Exception ex) when (
            ex is RedisException or TimeoutException)
        {
            _logger.LogWarning(
                ex,
                "Product cache invalidation failed. Existing entries will expire.");
        }
    }

    // GENERATE UNIQUE CACHE KEY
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
