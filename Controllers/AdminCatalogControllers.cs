using EdgeTech.API.Data;
using EdgeTech.API.Models;
using EdgeTech.API.Models.DTOs;
using EdgeTech.API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Driver;

namespace EdgeTech.API.Controllers;

[ApiController]
[Route("api/services")]
public class ServicesController : ControllerBase
{
    private readonly MongoDbContext _db;

    public ServicesController(MongoDbContext db)
    {
        _db = db;
    }

    [HttpGet]
    public async Task<IActionResult> GetAll()
    {
        var services = await _db.Services.Find(s => s.IsActive)
            .SortBy(s => s.DisplayOrder)
            .ThenBy(s => s.CreatedAt)
            .ThenBy(s => s.Id)
            .ToListAsync();

        return Ok(MapServices(services));
    }

    internal static List<ServiceItemDto> MapServices(List<ServiceItem> services)
    {
        var displayOrders = services
            .Where(s => s.DisplayOrder > 0)
            .ToDictionary(s => s.Id, s => s.DisplayOrder);
        var usedOrders = displayOrders.Values.ToHashSet();
        var nextOrder = 1;

        foreach (var service in services.Where(s => s.DisplayOrder <= 0).OrderBy(s => s.CreatedAt).ThenBy(s => s.Id))
        {
            while (usedOrders.Contains(nextOrder)) nextOrder++;
            displayOrders[service.Id] = nextOrder;
            usedOrders.Add(nextOrder++);
        }

        return services
            .OrderBy(s => displayOrders[s.Id])
            .ThenBy(s => s.Id)
            .Select(s => new ServiceItemDto(
                s.Id, s.Name, s.Images, s.Price, s.ShortDescription, s.Description, s.IsPerUnit, s.IsActive, displayOrders[s.Id]))
            .ToList();
    }
}

[ApiController]
[Route("api/admin/services")]
[Authorize(Roles = "Admin")]
public class AdminServicesController : ControllerBase
{
    private readonly MongoDbContext _db;
    private readonly IIdGeneratorService _ids;

    public AdminServicesController(MongoDbContext db, IIdGeneratorService ids)
    {
        _db = db;
        _ids = ids;
    }

    [HttpGet]
    public async Task<IActionResult> GetAll()
    {
        var services = await _db.Services.Find(_ => true)
            .SortBy(s => s.DisplayOrder)
            .ThenBy(s => s.CreatedAt)
            .ThenBy(s => s.Id)
            .ToListAsync();
        return Ok(ServicesController.MapServices(services));
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateServiceItemRequest req)
    {
        if (req.Price < 0) return BadRequest(new { message = "Price cannot be negative." });
        if (req.DisplayOrder < 0) return BadRequest(new { message = "Display order cannot be negative." });
        var existingServices = await _db.Services.Find(_ => true).ToListAsync();
        var item = new ServiceItem
        {
            Id = await _ids.NextAsync("services"),
            Name = req.Name.Trim(),
            Images = req.Images ?? [],
            Price = req.Price,
            ShortDescription = req.ShortDescription,
            Description = req.Description,
            IsPerUnit = req.IsPerUnit,
            IsActive = req.IsActive,
            DisplayOrder = req.DisplayOrder > 0
                ? req.DisplayOrder
                : Math.Max(existingServices.Count, existingServices.Select(s => s.DisplayOrder).DefaultIfEmpty(0).Max()) + 1,
            CreatedAt = DateTime.UtcNow
        };

        await _db.Services.InsertOneAsync(item);
        return Ok(new ServiceItemDto(item.Id, item.Name, item.Images, item.Price, item.ShortDescription, item.Description, item.IsPerUnit, item.IsActive, item.DisplayOrder));
    }

    [HttpPut("{id}")]
    public async Task<IActionResult> Update(int id, [FromBody] UpdateServiceItemRequest req)
    {
        if (req.Price < 0) return BadRequest(new { message = "Price cannot be negative." });
        if (req.DisplayOrder < 0) return BadRequest(new { message = "Display order cannot be negative." });
        var update = Builders<ServiceItem>.Update
            .Set(s => s.Name, req.Name.Trim())
            .Set(s => s.Images, req.Images ?? [])
            .Set(s => s.Price, req.Price)
            .Set(s => s.ShortDescription, req.ShortDescription)
            .Set(s => s.Description, req.Description)
            .Set(s => s.IsPerUnit, req.IsPerUnit)
            .Set(s => s.IsActive, req.IsActive)
            .Set(s => s.DisplayOrder, req.DisplayOrder);

        var result = await _db.Services.UpdateOneAsync(s => s.Id == id, update);
        if (result.MatchedCount == 0) return NotFound();
        return NoContent();
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(int id)
    {
        var result = await _db.Services.DeleteOneAsync(s => s.Id == id);
        if (result.DeletedCount == 0) return NotFound();
        return NoContent();
    }
}

[ApiController]
[Route("api/product-groups")]
public class ProductGroupsController : ControllerBase
{
    private readonly MongoDbContext _db;

    public ProductGroupsController(MongoDbContext db)
    {
        _db = db;
    }

    [HttpGet("home")]
    public async Task<IActionResult> GetHomeGroups()
    {
        var groups = await _db.ProductGroups.Find(g => g.IsActive).ToListAsync();
        var products = await _db.Products.Find(p => p.IsActive).ToListAsync();
        var categories = await _db.Categories.Find(c => c.IsActive).ToListAsync();
        var brands = await _db.Brands.Find(b => b.IsActive).ToListAsync();
        var orderLines = await _db.Orders.Find(o =>
            o.Status != OrderStatus.Cancelled
            && o.PaymentStatus != PaymentStatus.Failed
            && o.PaymentStatus != PaymentStatus.Cancelled
            && o.PaymentStatus != PaymentStatus.Refunded)
            .Project(o => new { o.CreatedAt, o.Items, o.Packages })
            .ToListAsync();
        // A projection skips the model's defaults, so orders saved before a field existed come back with null here.
        var orders = orderLines
            .Select(o => new { o.CreatedAt, Items = o.Items ?? [], Packages = o.Packages ?? [] })
            .ToList();

        var categoryMap = categories.ToDictionary(c => c.Id);
        var brandMap = brands.ToDictionary(b => b.Id);
        var productMap = products.ToDictionary(p => p.Id);
        var weekStart = DateTime.UtcNow.AddDays(-7);
        var latestPurchaseByProduct = orders
            .Where(order => order.CreatedAt >= weekStart)
            .SelectMany(order =>
                order.Items.Select(item => new { item.ProductId, PurchaseDate = order.CreatedAt })
                    .Concat(order.Packages.SelectMany(package =>
                        package.Items.Select(item => new { item.ProductId, PurchaseDate = order.CreatedAt }))))
            .GroupBy(purchase => purchase.ProductId)
            .ToDictionary(group => group.Key, group => group.Max(purchase => purchase.PurchaseDate));
        var packageSales = new Dictionary<int, int>();
        var productSales = new Dictionary<int, int>();
        // Products bought on their own, to separate products that appear in the same number of orders.
        var directSales = new Dictionary<int, int>();
        // Sales count orders, not units: one order for 300 metres of cable is one sale.
        foreach (var order in orders)
        {
            foreach (var id in order.Items.Select(item => item.ProductId).Distinct())
                directSales[id] = directSales.GetValueOrDefault(id) + 1;

            foreach (var id in order.Packages.Select(package => package.PackageId).Distinct())
                packageSales[id] = packageSales.GetValueOrDefault(id) + 1;

            var orderedProductIds = order.Items.Select(item => item.ProductId)
                .Concat(order.Packages.SelectMany(package => package.Items.Select(item => item.ProductId)))
                .Distinct();
            foreach (var id in orderedProductIds)
                productSales[id] = productSales.GetValueOrDefault(id) + 1;
        }

        List<ProductListDto> Build(string key) => groups
            .FirstOrDefault(g => g.Key == key)?.ProductIds
            .Where(productMap.ContainsKey)
            .Select(id =>
            {
                var p = productMap[id];
                return new ProductListDto(
                    p.Id,
                    p.Name,
                    p.Slug,
                    p.Price,
                    p.DiscountPrice,
                    p.Images.FirstOrDefault(i => i.IsPrimary)?.ImageUrl ?? p.Images.FirstOrDefault()?.ImageUrl,
                    p.Stock,
                    p.Availability,
                    p.IsFeatured,
                    categoryMap.GetValueOrDefault(p.CategoryId)?.Name ?? "Unknown",
                    brandMap.GetValueOrDefault(p.BrandId)?.Name ?? "Unknown",
                    p.Reviews.Any() ? Math.Round(p.Reviews.Average(r => r.Rating), 1) : 0,
                    p.Reviews.Count,
                    p.CategoryId,
                    categoryMap.GetValueOrDefault(p.CategoryId)?.Slug ?? string.Empty
                );
            })
            .ToList() ?? [];

        ProductListDto ToProductDto(Product p) => new(
            p.Id,
            p.Name,
            p.Slug,
            p.Price,
            p.DiscountPrice,
            p.Images.FirstOrDefault(i => i.IsPrimary)?.ImageUrl ?? p.Images.FirstOrDefault()?.ImageUrl,
            p.Stock,
            p.Availability,
            p.IsFeatured,
            categoryMap.GetValueOrDefault(p.CategoryId)?.Name ?? "Unknown",
            brandMap.GetValueOrDefault(p.BrandId)?.Name ?? "Unknown",
            p.Reviews.Any() ? Math.Round(p.Reviews.Average(r => r.Rating), 1) : 0,
            p.Reviews.Count,
            p.CategoryId,
            categoryMap.GetValueOrDefault(p.CategoryId)?.Slug ?? string.Empty
        );

        var featuredPackages = await _db.Packages.Find(p => p.IsActive && p.IsFeatured).ToListAsync();
        var bestSellingPackages = featuredPackages
            .OrderByDescending(p => packageSales.GetValueOrDefault(p.Id))
            .ThenByDescending(p => p.CreatedAt)
            .Take(5)
            .ToList();
        var bestSellingProducts = products
            .OrderByDescending(p => productSales.GetValueOrDefault(p.Id))
            .ThenByDescending(p => directSales.GetValueOrDefault(p.Id))
            .ThenByDescending(p => p.DiscountPrice ?? p.Price)
            .ThenByDescending(p => p.CreatedAt)
            .Take(5)
            .Select(ToProductDto)
            .ToList();
        var featuredProducts = products.Where(p => p.IsFeatured);
        var otherProducts = products.Where(p => !p.IsFeatured);
        var newArrivals = featuredProducts.OrderByDescending(p => p.CreatedAt)
            .Concat(otherProducts.OrderByDescending(p => p.CreatedAt))
            .Take(5)
            .Select(ToProductDto)
            .ToList();
        var mostPopular = featuredProducts
            .OrderByDescending(p => latestPurchaseByProduct.GetValueOrDefault(p.Id))
            .ThenByDescending(p => p.CreatedAt)
            .Concat(otherProducts
                .OrderByDescending(p => latestPurchaseByProduct.GetValueOrDefault(p.Id))
                .ThenByDescending(p => p.CreatedAt))
            .Take(5)
            .Select(ToProductDto)
            .ToList();

        return Ok(new
        {
            bestSellers = Build("best-sellers"),
            bestSellingPackages = await PackageMapper.MapManyAsync(_db, bestSellingPackages),
            bestSellingProducts,
            mostPopular,
            newArrivals
        });
    }
}

[ApiController]
[Route("api/admin/product-groups")]
[Authorize(Roles = "Admin")]
public class AdminProductGroupsController : ControllerBase
{
    private readonly MongoDbContext _db;
    private readonly IIdGeneratorService _ids;

    public AdminProductGroupsController(MongoDbContext db, IIdGeneratorService ids)
    {
        _db = db;
        _ids = ids;
    }

    [HttpGet]
    public async Task<IActionResult> GetAll()
    {
        var groups = await _db.ProductGroups.Find(_ => true)
            .SortBy(g => g.Name)
            .ToListAsync();

        return Ok(groups.Select(g => new ProductGroupDto(g.Id, g.Key, g.Name, g.IsActive, g.ProductIds, g.UpdatedAt)));
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateProductGroupRequest req)
    {
        var group = new ProductGroup
        {
            Id = await _ids.NextAsync("productGroups"),
            Key = req.Key,
            Name = req.Name,
            IsActive = req.IsActive,
            ProductIds = req.ProductIds.Distinct().ToList(),
            UpdatedAt = DateTime.UtcNow
        };

        await _db.ProductGroups.InsertOneAsync(group);
        return Ok(new ProductGroupDto(group.Id, group.Key, group.Name, group.IsActive, group.ProductIds, group.UpdatedAt));
    }

    [HttpPut("{id}")]
    public async Task<IActionResult> Update(int id, [FromBody] UpdateProductGroupRequest req)
    {
        var update = Builders<ProductGroup>.Update
            .Set(g => g.Name, req.Name)
            .Set(g => g.IsActive, req.IsActive)
            .Set(g => g.ProductIds, req.ProductIds.Distinct().ToList())
            .Set(g => g.UpdatedAt, DateTime.UtcNow);

        var result = await _db.ProductGroups.UpdateOneAsync(g => g.Id == id, update);
        if (result.MatchedCount == 0) return NotFound();
        return NoContent();
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(int id)
    {
        var result = await _db.ProductGroups.DeleteOneAsync(g => g.Id == id);
        if (result.DeletedCount == 0) return NotFound();
        return NoContent();
    }
}
