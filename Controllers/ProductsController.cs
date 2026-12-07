
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShopSphere.Api.DTOs;
using ShopSphere.Api.Services;

namespace ShopSphere.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class ProductsController : ControllerBase
{
    private const long MaxImageSize = 5 * 1024 * 1024;

    private readonly ProductService _productService;
    private readonly IWebHostEnvironment _environment;

    public ProductsController(
        ProductService productService,
        IWebHostEnvironment environment)
    {
        _productService = productService;
        _environment = environment;
    }

    // GET: api/products
    [AllowAnonymous]
    [HttpGet]
    public async Task<IActionResult> GetProducts(
        [FromQuery] string? search,
        [FromQuery] string? category,
        [FromQuery] decimal? minPrice,
        [FromQuery] decimal? maxPrice,
        [FromQuery] string? sortBy = "newest",
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 12)
    {
        if (minPrice < 0 || maxPrice < 0 ||
            (minPrice.HasValue &&
             maxPrice.HasValue &&
             minPrice.Value > maxPrice.Value))
        {
            return BadRequest(new
            {
                message = "Invalid price range."
            });
        }

        if (page < 1 || pageSize < 1 || pageSize > 100)
        {
            return BadRequest(new
            {
                message = "Page must be positive and pageSize must be between 1 and 100."
            });
        }

        var result = await _productService.GetProductsAsync(
            search,
            category,
            minPrice,
            maxPrice,
            sortBy,
            page,
            pageSize);

        return Ok(new
        {
            items = result.Items,
            totalItems = result.Total,
            page,
            pageSize,
            totalPages = (int)Math.Ceiling(
                result.Total / (double)pageSize)
        });
    }

    // GET: api/products/{id}
    [AllowAnonymous]
    [HttpGet("{id}")]
    public async Task<IActionResult> GetProduct(string id)
    {
        var product = await _productService.GetByIdAsync(id);

        if (product == null)
        {
            return NotFound(new
            {
                message = "Product not found."
            });
        }

        return Ok(product);
    }

    // POST: api/products/upload-image
    // Upload an image before creating or updating a product.
    [Authorize(Roles = "Admin")]
    [HttpPost("upload-image")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(MaxImageSize)]
    public async Task<IActionResult> UploadImage(IFormFile file)
    {
        if (file == null || file.Length == 0)
        {
            return BadRequest(new
            {
                message = "Please select an image."
            });
        }

        if (file.Length > MaxImageSize)
        {
            return BadRequest(new
            {
                message = "Image size cannot exceed 5 MB."
            });
        }

        var (extension, contentType) =
            await ValidateImageAsync(file);

        if (extension == null || contentType == null)
        {
            return BadRequest(new
            {
                message = "Only valid JPG, PNG and WebP images are allowed."
            });
        }

        var webRoot = _environment.WebRootPath
            ?? Path.Combine(
                _environment.ContentRootPath,
                "wwwroot");

        var uploadDirectory = Path.Combine(
            webRoot,
            "uploads",
            "products");

        Directory.CreateDirectory(uploadDirectory);

        // Never use the original client-supplied filename.
        var fileName = $"{Guid.NewGuid():N}{extension}";

        var filePath = Path.Combine(
            uploadDirectory,
            fileName);

        await using (var stream = new FileStream(
            filePath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None))
        {
            await file.CopyToAsync(
                stream,
                HttpContext.RequestAborted);
        }

        var imageUrl =
            $"{Request.Scheme}://{Request.Host}/uploads/products/{fileName}";

        return Ok(new
        {
            imageUrl
        });
    }

    // Validate actual image file signatures.
    private static async Task<(string? Extension, string? ContentType)>
        ValidateImageAsync(IFormFile file)
    {
        var header = new byte[12];

        await using var stream = file.OpenReadStream();

        var bytesRead = await stream.ReadAsync(
            header.AsMemory(0, header.Length));

        // JPEG
        if (bytesRead >= 3 &&
            header[0] == 0xFF &&
            header[1] == 0xD8 &&
            header[2] == 0xFF &&
            file.ContentType == "image/jpeg")
        {
            return (".jpg", "image/jpeg");
        }

        // PNG
        if (bytesRead >= 8 &&
            header[0] == 0x89 &&
            header[1] == 0x50 &&
            header[2] == 0x4E &&
            header[3] == 0x47 &&
            header[4] == 0x0D &&
            header[5] == 0x0A &&
            header[6] == 0x1A &&
            header[7] == 0x0A &&
            file.ContentType == "image/png")
        {
            return (".png", "image/png");
        }

        // WebP
        if (bytesRead >= 12 &&
            header[0] == (byte)'R' &&
            header[1] == (byte)'I' &&
            header[2] == (byte)'F' &&
            header[3] == (byte)'F' &&
            header[8] == (byte)'W' &&
            header[9] == (byte)'E' &&
            header[10] == (byte)'B' &&
            header[11] == (byte)'P' &&
            file.ContentType == "image/webp")
        {
            return (".webp", "image/webp");
        }

        return (null, null);
    }

    // POST: api/products
    [Authorize(Roles = "Admin")]
    [HttpPost]
    public async Task<IActionResult> CreateProduct(
        [FromBody] CreateProductDto dto)
    {
        var product = await _productService.CreateAsync(dto);

        return CreatedAtAction(
            nameof(GetProduct),
            new { id = product.Id },
            product);
    }

    // PUT: api/products/{id}
    [Authorize(Roles = "Admin")]
    [HttpPut("{id}")]
    public async Task<IActionResult> UpdateProduct(
        string id,
        [FromBody] UpdateProductDto dto)
    {
        var product = await _productService.UpdateAsync(id, dto);

        if (product == null)
        {
            return NotFound(new
            {
                message = "Product not found."
            });
        }

        return Ok(product);
    }

    // DELETE: api/products/{id}
    [Authorize(Roles = "Admin")]
    [HttpDelete("{id}")]
    public async Task<IActionResult> DeleteProduct(string id)
    {
        var deleted = await _productService.DeleteAsync(id);

        if (!deleted)
        {
            return NotFound(new
            {
                message = "Product not found."
            });
        }

        return NoContent();
    }
}
