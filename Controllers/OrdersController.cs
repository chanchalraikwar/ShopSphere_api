
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShopSphere.Api.DTOs.Orders;
using ShopSphere.Api.Models;
using ShopSphere.Api.Services;

namespace ShopSphere.Api.Controllers;

[ApiController]
[Route("api/orders")]
[Authorize]
public class OrdersController : ControllerBase
{
    private readonly OrderService _orderService;

    public OrdersController(OrderService orderService)
    {
        _orderService = orderService;
    }

    [HttpPost]
    public async Task<IActionResult> CreateOrder(
        [FromBody] CreateOrderRequest request)
    {
        var userId = User.FindFirstValue(
            ClaimTypes.NameIdentifier);

        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized(new { message = "User identity not found." });

        try
        {
            var order = await _orderService.CreateOrderAsync(
                userId,
                request,
                HttpContext.RequestAborted);

            var response = MapOrder(order);

            return CreatedAtAction(
                nameof(GetOrder),
                new { id = response.Id },
                response);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpGet("my-orders")]
    public async Task<IActionResult> GetMyOrders(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 10)
    {
        var userId = User.FindFirstValue(
            ClaimTypes.NameIdentifier);

        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized(new { message = "User identity not found." });

        var result = await _orderService.GetMyOrdersAsync(
            userId,
            page,
            pageSize,
            HttpContext.RequestAborted);

        return Ok(MapPagedResult(result.Orders, result.TotalCount, page, pageSize));
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> GetOrder(string id)
    {
        var userId = User.FindFirstValue(
            ClaimTypes.NameIdentifier);

        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized(new { message = "User identity not found." });

        var order = await _orderService.GetOrderAsync(
            id,
            userId,
            HttpContext.RequestAborted);

        if (order is null)
            return NotFound(new { message = "Order not found." });

        return Ok(MapOrder(order));
    }

    // ADMIN: GET /api/orders/admin/all?page=1&pageSize=10
    [HttpGet("admin/all")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> GetAllOrders(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 10)
    {
        var result = await _orderService.GetAllOrdersAsync(
            page,
            pageSize,
            HttpContext.RequestAborted);

        return Ok(MapPagedResult(result.Orders, result.TotalCount, page, pageSize));
    }

    // ADMIN: GET /api/orders/admin/search?q=customer@example.com
    [HttpGet("admin/search")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> SearchOrders(
        [FromQuery] string q,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 10)
    {
        try
        {
            var result = await _orderService.SearchOrdersAsync(
                q,
                page,
                pageSize,
                HttpContext.RequestAborted);

            return Ok(MapPagedResult(
                result.Orders,
                result.TotalCount,
                page,
                pageSize));
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    // ADMIN: PUT /api/orders/admin/{id}/status
    [HttpPut("admin/{id}/status")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> UpdateOrderStatus(
        string id,
        [FromBody] UpdateOrderStatusRequest request)
    {
        try
        {
            var order = await _orderService.UpdateOrderStatusAsync(
                id,
                request.Status,
                HttpContext.RequestAborted);

            if (order is null)
                return NotFound(new { message = "Order not found." });

            return Ok(MapOrder(order));
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { message = ex.Message });
        }
    }

    private static object MapPagedResult(
        List<Order> orders,
        long totalCount,
        int page,
        int pageSize)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        return new
        {
            items = orders.Select(MapOrder),
            page,
            pageSize,
            totalCount,
            totalPages = (int)Math.Ceiling(
                totalCount / (double)pageSize)
        };
    }

    private static OrderResponse MapOrder(Order order)
    {
        return new OrderResponse
        {
            Id = order.Id ?? string.Empty,
            CustomerName = order.CustomerName,
            Email = order.Email,

            ShippingAddress = new ShippingAddressResponse
            {
                FullName = order.ShippingAddress.FullName,
                Phone = order.ShippingAddress.Phone,
                Address = order.ShippingAddress.Address,
                City = order.ShippingAddress.City,
                Province = order.ShippingAddress.Province,
                PostalCode = order.ShippingAddress.PostalCode,
                Country = order.ShippingAddress.Country
            },

            Items = order.Items.Select(item =>
                new OrderItemResponse
                {
                    ProductId = item.ProductId,
                    ProductName = item.ProductName,
                    UnitPrice = item.UnitPrice,
                    Quantity = item.Quantity,
                    LineTotal = item.LineTotal
                }).ToList(),

            Subtotal = order.Subtotal,
            ShippingCost = order.ShippingCost,
            Tax = order.Tax,
            Total = order.Total,
            Status = order.Status,
            PaymentStatus = order.PaymentStatus,
            CreatedAtUtc = order.CreatedAtUtc,
            UpdatedAtUtc = order.UpdatedAtUtc
        };
    }
}
