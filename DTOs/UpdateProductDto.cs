
using System.ComponentModel.DataAnnotations;

namespace ShopSphere.Api.DTOs;

public class UpdateProductDto
{
    [Required]
    [StringLength(150, MinimumLength = 2)]
    public string Name { get; set; } = string.Empty;

    [StringLength(2000)]
    public string Description { get; set; } = string.Empty;

    [Range(0.01, 1000000)]
    public decimal Price { get; set; }

    [Required]
    [StringLength(80)]
    public string Category { get; set; } = string.Empty;

    [SafeImageUrl]
    [StringLength(500)]
    public string ImageUrl { get; set; } = string.Empty;

    [Range(0, 1000000)]
    public int StockQuantity { get; set; }

    public bool IsActive { get; set; } = true;
}
