
using Microsoft.AspNetCore.Mvc;
using MongoDB.Driver;
using ShopSphere.Api.Data;
using ShopSphere.Api.Models;

namespace ShopSphere.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class SeedController : ControllerBase
{
    private readonly IMongoCollection<Product> _products;

    public SeedController(MongoDbContext context)
    {
        _products = context.Database
            .GetCollection<Product>("Products");
    }

    [HttpPost("products")]
    public async Task<IActionResult> SeedProducts()
    {
        var count = await _products.CountDocumentsAsync(
            Builders<Product>.Filter.Empty);

        if (count > 0)
        {
            return Ok(new
            {
                message = "Products already exist.",
                count
            });
        }

        var products = new List<Product>
        {
            new()
            {
                Name = "Wireless Bluetooth Headphones",
                Description = "Over-ear wireless headphones with noise isolation and comfortable ear cushions.",
                Price = 89.99m,
                Category = "Electronics",
                ImageUrl = "/images/headphones.jpg",
                StockQuantity = 35
            },
            new()
            {
                Name = "Smart Watch Series X",
                Description = "Smart watch with fitness tracking, heart-rate monitoring and notifications.",
                Price = 129.99m,
                Category = "Electronics",
                ImageUrl = "/images/smart-watch.jpg",
                StockQuantity = 20
            },
            new()
            {
                Name = "Premium Cotton T-Shirt",
                Description = "Soft, breathable cotton T-shirt for everyday wear.",
                Price = 24.99m,
                Category = "Fashion",
                ImageUrl = "/images/tshirt.jpg",
                StockQuantity = 100
            },
            new()
            {
                Name = "Running Shoes",
                Description = "Lightweight running shoes with cushioned soles.",
                Price = 74.99m,
                Category = "Fashion",
                ImageUrl = "/images/running-shoes.jpg",
                StockQuantity = 45
            },
            new()
            {
                Name = "Modern Desk Lamp",
                Description = "Minimalist LED desk lamp with adjustable brightness.",
                Price = 39.99m,
                Category = "Home",
                ImageUrl = "/images/desk-lamp.jpg",
                StockQuantity = 28
            },
            new()
            {
                Name = "Ceramic Coffee Mug",
                Description = "Reusable ceramic coffee mug with a comfortable handle.",
                Price = 14.99m,
                Category = "Home",
                ImageUrl = "/images/coffee-mug.jpg",
                StockQuantity = 75
            },
            new()
            {
                Name = "Stainless Steel Water Bottle",
                Description = "Insulated reusable water bottle for hot and cold drinks.",
                Price = 22.99m,
                Category = "Sports",
                ImageUrl = "/images/water-bottle.jpg",
                StockQuantity = 60
            },
            new()
            {
                Name = "Yoga Exercise Mat",
                Description = "Non-slip exercise mat for yoga, stretching and workouts.",
                Price = 34.99m,
                Category = "Sports",
                ImageUrl = "/images/yoga-mat.jpg",
                StockQuantity = 40
            }
        };

        await _products.InsertManyAsync(products);

        return Ok(new
        {
            message = "Sample products created successfully.",
            count = products.Count
        });
    }
}
