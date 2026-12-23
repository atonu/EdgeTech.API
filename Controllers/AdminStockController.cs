using EdgeTech.API.Data;
using EdgeTech.API.Models;
using EdgeTech.API.Models.DTOs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Driver;

namespace EdgeTech.API.Controllers;

[ApiController]
[Route("api/admin/stock")]
[Authorize(Roles = "Admin")]
public class AdminStockController(MongoDbContext db) : ControllerBase
{
    /// <summary>"Running low" starts at this count for products without a level of their own.</summary>
    public const int DefaultLowStockLevel = 5;

    [HttpGet]
    public async Task<IActionResult> GetAll()
    {
        var products = await db.Products.Find(_ => true).ToListAsync();
        var categories = (await db.Categories.Find(_ => true).ToListAsync()).ToDictionary(c => c.Id, c => c.Name);
        var brands = (await db.Brands.Find(_ => true).ToListAsync()).ToDictionary(b => b.Id, b => b.Name);
        return Ok(products.OrderBy(p => p.Name).Select(p => ToDto(p, categories, brands)));
    }

    [HttpPatch("{id:int}")]
    public async Task<IActionResult> Update(int id, [FromBody] UpdateStockRequest req)
    {
        if (req.LowStockLevel < 0) return BadRequest(new { message = "The low-stock level cannot be below 0." });

        var update = Builders<Product>.Update.Set(p => p.UpdatedAt, DateTime.UtcNow);
        if (req.Stock is { } stock) update = update.Set(p => p.Stock, stock);
        if (req.LowStockLevel is { } level) update = update.Set(p => p.LowStockLevel, level);
        if (req.Availability is { } availability) update = update.Set(p => p.Availability, availability);

        var product = await db.Products.FindOneAndUpdateAsync<Product>(p => p.Id == id, update,
            new FindOneAndUpdateOptions<Product, Product> { ReturnDocument = ReturnDocument.After });
        if (product == null) return NotFound();

        var category = await db.Categories.Find(c => c.Id == product.CategoryId).FirstOrDefaultAsync();
        var brand = await db.Brands.Find(b => b.Id == product.BrandId).FirstOrDefaultAsync();
        return Ok(ToDto(product, new() { [product.CategoryId] = category?.Name ?? "" }, new() { [product.BrandId] = brand?.Name ?? "" }));
    }

    private static StockItemDto ToDto(Product p, Dictionary<int, string> categories, Dictionary<int, string> brands) => new(
        p.Id, p.Name, p.Slug, p.SKU,
        p.Images.FirstOrDefault(i => i.IsPrimary)?.ImageUrl ?? p.Images.FirstOrDefault()?.ImageUrl,
        categories.GetValueOrDefault(p.CategoryId, ""), brands.GetValueOrDefault(p.BrandId, ""),
        p.Stock, p.LowStockLevel ?? DefaultLowStockLevel, p.Availability, p.IsActive);
}
