
using System.ComponentModel.DataAnnotations;

namespace ShopSphere.Api.DTOs.Orders;

public class UpdateOrderStatusRequest
{
    [Required]
    public string Status { get; set; } = string.Empty;
}
