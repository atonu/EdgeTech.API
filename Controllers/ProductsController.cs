using System.Security.Claims;
using EdgeTech.API.Data;
using EdgeTech.API.Models;
using EdgeTech.API.Models.DTOs;
using EdgeTech.API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Driver;

namespace EdgeTech.API.Controllers;

[ApiController]
[Route("api/products")]
public class ProductsController : ControllerBase
{
    private readonly MongoDbContext _db;
    private readonly IIdGeneratorService _ids;

    public ProductsController(MongoDbContext db, IIdGeneratorService ids)
    {
        _db = db;
        _ids = ids;
    }

    [HttpGet]
    public async Task<IActionResult> GetAll(
        [FromQuery] string? search,
        [FromQuery] string? category,
        [FromQuery] string? subcategory,
        [FromQuery] string? brand,
        [FromQuery] bool? featured,
        [FromQuery] bool? onSale,
        [FromQuery] decimal? minPrice,
        [FromQuery] decimal? maxPrice,
        [FromQuery] string? sort = "newest",
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 12)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var categories = await _db.Categories.Find(_ => true).ToListAsync();
        var brands = await _db.Brands.Find(_ => true).ToListAsync();

        HashSet<int>? categoryIds = string.IsNullOrEmpty(category)
            ? null
            : GetCategoryAndDescendantIds(category, categories);
        HashSet<int>? subcategoryIds = string.IsNullOrEmpty(subcategory)
            ? null
            : GetCategoryAndDescendantIds(subcategory, categories);

        var brandIds = string.IsNullOrEmpty(brand)
            ? null
            : brands.Where(b => b.Slug == brand).Select(b => b.Id).ToHashSet();

        var items = await _db.Products.Find(p => p.IsActive).ToListAsync();

        IEnumerable<Product> query = items;

        // Every word must match somewhere, so "dahua camera" finds Dahua products in a camera category.
        string[] searchTerms = [];
        var categoryById = categories.ToDictionary(c => c.Id);
        var brandById = brands.ToDictionary(b => b.Id);
        string KeyFields(Product p) =>
            $"{p.Name} {brandById.GetValueOrDefault(p.BrandId)?.Name} {categoryById.GetValueOrDefault(p.CategoryId)?.Name} {p.SKU}";
        string SecondaryFields(Product p)
        {
            var parentId = categoryById.GetValueOrDefault(p.CategoryId)?.ParentCategoryId;
            var parentName = parentId.HasValue ? categoryById.GetValueOrDefault(parentId.Value)?.Name : null;
            return $"{parentName} {p.ShortDescription} {p.Description}";
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            searchTerms = SearchTerms(search);
            query = query.Where(p => MatchesAll(searchTerms, KeyFields(p) + " " + SecondaryFields(p)));
        }

        if (categoryIds != null)
            query = query.Where(p => categoryIds.Contains(p.CategoryId));

        if (subcategoryIds != null)
            query = query.Where(p => subcategoryIds.Contains(p.CategoryId));

        if (brandIds != null && brandIds.Count > 0)
            query = query.Where(p => brandIds.Contains(p.BrandId));

        if (featured.HasValue)
            query = query.Where(p => p.IsFeatured == featured.Value);

        if (onSale == true)
            query = query.Where(p => p.DiscountPrice.HasValue && p.DiscountPrice.Value < p.Price);

        if (minPrice.HasValue)
            query = query.Where(p => (p.DiscountPrice ?? p.Price) >= minPrice.Value);

        if (maxPrice.HasValue)
            query = query.Where(p => (p.DiscountPrice ?? p.Price) <= maxPrice.Value);

        query = sort switch
        {
            "price-asc" => query.OrderBy(p => p.DiscountPrice ?? p.Price),
            "price-desc" => query.OrderByDescending(p => p.DiscountPrice ?? p.Price),
            "name" or "name-asc" => query.OrderBy(p => p.Name),
            "popular" => query.OrderByDescending(p => p.Reviews.Count).ThenByDescending(p => p.CreatedAt),
            // Name, brand, category and SKU matches come before products that only mention the words in their description.
            _ when searchTerms.Length > 0 => query.OrderByDescending(p => MatchesAll(searchTerms, KeyFields(p))).ThenByDescending(p => p.CreatedAt),
            _ => query.OrderByDescending(p => p.CreatedAt)
        };

        var total = query.Count();
        var pageItems = query.Skip((page - 1) * pageSize).Take(pageSize).ToList();

        var dtos = pageItems.Select(p => MapToListDto(p, categoryById, brandById)).ToList();

        return Ok(new PagedResult<ProductListDto>(dtos, total, page, pageSize, (int)Math.Ceiling((double)total / pageSize)));
    }

    [HttpGet("featured")]
    public async Task<IActionResult> GetFeatured([FromQuery] int count = 8)
    {
        count = Math.Clamp(count, 1, 50);
        var products = await _db.Products.Find(p => p.IsActive && p.IsFeatured)
            .SortByDescending(p => p.CreatedAt)
            .Limit(count)
            .ToListAsync();

        var categoryMap = (await _db.Categories.Find(_ => true).ToListAsync()).ToDictionary(c => c.Id);
        var brandMap = (await _db.Brands.Find(_ => true).ToListAsync()).ToDictionary(b => b.Id);

        return Ok(products.Select(p => MapToListDto(p, categoryMap, brandMap)));
    }

    [HttpGet("{slug}")]
    public async Task<IActionResult> GetBySlug(string slug)
    {
        var product = await _db.Products.Find(p => p.Slug == slug && p.IsActive).FirstOrDefaultAsync();
        if (product == null) return NotFound();

        var category = await _db.Categories.Find(c => c.Id == product.CategoryId).FirstOrDefaultAsync();
        var brand = await _db.Brands.Find(b => b.Id == product.BrandId).FirstOrDefaultAsync();

        return Ok(MapToDto(product, category, brand));
    }

    [HttpPost]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Create([FromBody] CreateProductRequest req)
    {
        var categoryExists = await _db.Categories.Find(c => c.Id == req.CategoryId && c.IsActive).AnyAsync();
        if (!categoryExists) return BadRequest(new { message = "A valid category is required for every product" });

        var brandExists = await _db.Brands.Find(b => b.Id == req.BrandId && b.IsActive).AnyAsync();
        if (!brandExists) return BadRequest(new { message = "A valid brand is required for every product" });

        var slug = GenerateSlug(req.Name);
        if (await _db.Products.Find(p => p.Slug == slug).AnyAsync())
            slug = $"{slug}-{Guid.NewGuid().ToString()[..6]}";

        var nextProductId = await _ids.NextAsync("products");

        var specs = new List<ProductSpecification>();
        if (req.Specifications != null)
        {
            foreach (var spec in req.Specifications.OrderBy(s => s.DisplayOrder))
            {
                specs.Add(new ProductSpecification
                {
                    Id = await _ids.NextAsync("productSpecifications"),
                    ProductId = nextProductId,
                    Key = spec.Key,
                    Value = spec.Value,
                    DisplayOrder = spec.DisplayOrder
                });
            }
        }

        var product = new Product
        {
            Id = nextProductId,
            Name = req.Name,
            Slug = slug,
            Description = req.Description,
            ShortDescription = req.ShortDescription,
            Price = req.Price,
            DiscountPrice = req.DiscountPrice,
            SKU = req.SKU,
            Stock = req.Stock,
            Availability = req.Availability,
            CategoryId = req.CategoryId,
            BrandId = req.BrandId,
            IsFeatured = req.IsFeatured,
            Specifications = specs
        };

        await _db.Products.InsertOneAsync(product);
        return CreatedAtAction(nameof(GetBySlug), new { slug = product.Slug }, new { id = product.Id, slug = product.Slug });
    }

    [HttpPut("{id}")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Update(int id, [FromBody] UpdateProductRequest req)
    {
        var product = await _db.Products.Find(p => p.Id == id).FirstOrDefaultAsync();
        if (product == null) return NotFound();

        var categoryExists = await _db.Categories.Find(c => c.Id == req.CategoryId && c.IsActive).AnyAsync();
        if (!categoryExists) return BadRequest(new { message = "A valid category is required for every product" });

        var brandExists = await _db.Brands.Find(b => b.Id == req.BrandId && b.IsActive).AnyAsync();
        if (!brandExists) return BadRequest(new { message = "A valid brand is required for every product" });

        product.Name = req.Name;
        product.Description = req.Description;
        product.ShortDescription = req.ShortDescription;
        product.Price = req.Price;
        product.DiscountPrice = req.DiscountPrice;
        product.SKU = req.SKU;
        product.Stock = req.Stock;
        product.Availability = req.Availability;
        product.CategoryId = req.CategoryId;
        product.BrandId = req.BrandId;
        product.IsFeatured = req.IsFeatured;
        product.IsActive = req.IsActive;
        product.UpdatedAt = DateTime.UtcNow;

        if (req.Specifications != null)
        {
            var specs = new List<ProductSpecification>();
            foreach (var spec in req.Specifications.OrderBy(s => s.DisplayOrder))
            {
                specs.Add(new ProductSpecification
                {
                    Id = await _ids.NextAsync("productSpecifications"),
                    ProductId = product.Id,
                    Key = spec.Key,
                    Value = spec.Value,
                    DisplayOrder = spec.DisplayOrder
                });
            }
            product.Specifications = specs;
        }

        await _db.Products.ReplaceOneAsync(p => p.Id == id, product);
        return NoContent();
    }

    [HttpPatch("{id}/featured")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> ToggleFeatured(int id, [FromBody] ToggleFeaturedRequest req)
    {
        var update = Builders<Product>.Update
            .Set(p => p.IsFeatured, req.IsFeatured)
            .Set(p => p.UpdatedAt, DateTime.UtcNow);
        var filter = Builders<Product>.Filter.Eq(p => p.Id, id);

        var result = await _db.Products.FindOneAndUpdateAsync(filter, update, new FindOneAndUpdateOptions<Product, Product>
        {
            ReturnDocument = ReturnDocument.After
        });

        if (result == null) return NotFound();
        return Ok(new { isFeatured = result.IsFeatured });
    }

    [HttpDelete("{id}")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Delete(int id)
    {
        var result = await _db.Products.UpdateOneAsync(p => p.Id == id,
            Builders<Product>.Update.Set(p => p.IsActive, false).Set(p => p.UpdatedAt, DateTime.UtcNow));
        if (result.MatchedCount == 0) return NotFound();
        return NoContent();
    }

    [HttpPost("{id}/images")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> AddImage(int id, [FromBody] AddProductImageRequest req)
    {
        // Only accept paths the frontend's own uploader produces — never an arbitrary external URL.
        if (string.IsNullOrWhiteSpace(req.ImageUrl) || !req.ImageUrl.StartsWith("/product-images/"))
            return BadRequest(new { message = "imageUrl must be a path under /product-images/." });

        var product = await _db.Products.Find(p => p.Id == id).FirstOrDefaultAsync();
        if (product == null) return NotFound();

        var image = new ProductImage
        {
            Id = await _ids.NextAsync("productImages"),
            ProductId = id,
            ImageUrl = req.ImageUrl,
            IsPrimary = !product.Images.Any(),
            DisplayOrder = product.Images.Count
        };

        product.Images.Add(image);
        product.UpdatedAt = DateTime.UtcNow;

        await _db.Products.ReplaceOneAsync(p => p.Id == id, product);
        return Ok(new ProductImageDto(image.Id, image.ImageUrl, image.IsPrimary, image.DisplayOrder));
    }

    [HttpPatch("{id}/images/{imageId}/primary")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> SetPrimaryImage(int id, int imageId)
    {
        var product = await _db.Products.Find(p => p.Id == id).FirstOrDefaultAsync();
        if (product == null) return NotFound();

        if (!product.Images.Any(i => i.Id == imageId)) return NotFound();

        foreach (var img in product.Images)
            img.IsPrimary = img.Id == imageId;
        product.UpdatedAt = DateTime.UtcNow;

        await _db.Products.ReplaceOneAsync(p => p.Id == id, product);
        return NoContent();
    }

    [HttpDelete("{id}/images/{imageId}")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> DeleteImage(int id, int imageId)
    {
        var product = await _db.Products.Find(p => p.Id == id).FirstOrDefaultAsync();
        if (product == null) return NotFound();

        var image = product.Images.FirstOrDefault(i => i.Id == imageId);
        if (image == null) return NotFound();

        var wasPrimary = image.IsPrimary;
        product.Images = product.Images.Where(i => i.Id != imageId).ToList();
        if (wasPrimary)
        {
            var newPrimary = product.Images.FirstOrDefault();
            if (newPrimary != null) newPrimary.IsPrimary = true;
        }
        product.UpdatedAt = DateTime.UtcNow;

        await _db.Products.ReplaceOneAsync(p => p.Id == id, product);
        return NoContent();
    }

    [HttpGet("{id}/reviews")]
    public async Task<IActionResult> GetReviews(int id)
    {
        var product = await _db.Products.Find(p => p.Id == id).FirstOrDefaultAsync();
        if (product == null) return NotFound();

        var userIds = product.Reviews.Select(r => r.UserId).Distinct().ToList();
        var users = await _db.Users.Find(u => userIds.Contains(u.Id)).ToListAsync();
        var userMap = users.ToDictionary(u => u.Id, u => $"{u.FirstName} {u.LastName}".Trim());

        var dtos = product.Reviews
            .OrderByDescending(r => r.CreatedAt)
            .Select(r => new ReviewDto(
                r.Id,
                r.UserId,
                userMap.TryGetValue(r.UserId, out var name) && !string.IsNullOrWhiteSpace(name) ? name : "Customer",
                r.Rating,
                r.Comment,
                r.CreatedAt
            ))
            .ToList();

        return Ok(dtos);
    }

    [HttpPost("{id}/reviews")]
    [Authorize]
    public async Task<IActionResult> AddReview(int id, [FromBody] CreateReviewRequest req)
    {
        if (req.Rating < 1 || req.Rating > 5)
            return BadRequest(new { message = "Rating must be between 1 and 5 stars." });

        var product = await _db.Products.Find(p => p.Id == id).FirstOrDefaultAsync();
        if (product == null) return NotFound();

        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var user = await _db.Users.Find(u => u.Id == userId).FirstOrDefaultAsync();
        var userName = user != null ? $"{user.FirstName} {user.LastName}".Trim() : "Customer";
        if (string.IsNullOrWhiteSpace(userName)) userName = "Customer";

        var existingReview = product.Reviews.FirstOrDefault(r => r.UserId == userId);
        Review review;
        if (existingReview != null)
        {
            existingReview.Rating = req.Rating;
            existingReview.Comment = req.Comment;
            existingReview.CreatedAt = DateTime.UtcNow;
            review = existingReview;
        }
        else
        {
            var nextId = await _ids.NextAsync("reviews");
            review = new Review
            {
                Id = nextId,
                ProductId = id,
                UserId = userId,
                Rating = req.Rating,
                Comment = req.Comment,
                CreatedAt = DateTime.UtcNow
            };
            product.Reviews.Add(review);
        }

        product.UpdatedAt = DateTime.UtcNow;
        await _db.Products.ReplaceOneAsync(p => p.Id == id, product);

        var avgRating = product.Reviews.Any() ? Math.Round(product.Reviews.Average(r => r.Rating), 1) : 0;
        var reviewCount = product.Reviews.Count;

        var dto = new ReviewDto(review.Id, review.UserId, userName, review.Rating, review.Comment, review.CreatedAt);
        return Ok(new { review = dto, averageRating = avgRating, reviewCount });
    }

    private static ProductListDto MapToListDto(Product p, Dictionary<int, Category> categoryMap, Dictionary<int, Brand> brandMap) => new(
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

    // Lower-cased words without hyphens or a plural "s": "Wi-Fi cameras" becomes ["wifi", "camera"].
    internal static string[] SearchTerms(string search) => search
        .ToLowerInvariant()
        .Replace("-", "")
        .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
        .Select(t => t.Length > 3 && t.EndsWith('s') && !t.EndsWith("ss") ? t[..^1] : t)
        .Distinct()
        .ToArray();

    internal static bool MatchesAll(string[] terms, string text)
    {
        var haystack = text.ToLowerInvariant().Replace("-", "");
        return terms.All(haystack.Contains);
    }

    private static HashSet<int> GetCategoryAndDescendantIds(string slug, List<Category> categories)
    {
        var ids = categories.Where(c => c.Slug == slug).Select(c => c.Id).ToHashSet();
        var parentIds = new HashSet<int>(ids);
        while (parentIds.Count > 0)
        {
            var children = categories
                .Where(c => c.ParentCategoryId.HasValue && parentIds.Contains(c.ParentCategoryId.Value))
                .Select(c => c.Id)
                .Where(ids.Add)
                .ToHashSet();
            parentIds = children;
        }

        return ids;
    }

    private static ProductDto MapToDto(Product p, Category? category, Brand? brand) => new(
        p.Id, p.Name, p.Slug, p.Description, p.ShortDescription,
        p.Price, p.DiscountPrice, p.SKU, p.Stock,
        p.Availability,
        p.IsFeatured, p.IsActive,
        p.CategoryId, category?.Name ?? "Unknown", category?.Slug ?? string.Empty,
        p.BrandId, brand?.Name ?? "Unknown", brand?.Slug ?? string.Empty,
        p.Images.FirstOrDefault(i => i.IsPrimary)?.ImageUrl ?? p.Images.FirstOrDefault()?.ImageUrl,
        p.Images.Select(i => new ProductImageDto(i.Id, i.ImageUrl, i.IsPrimary, i.DisplayOrder)).ToList(),
        p.Specifications.OrderBy(s => s.DisplayOrder).Select(s => new ProductSpecDto(s.Id, s.Key, s.Value, s.DisplayOrder)).ToList(),
        p.Reviews.Any() ? Math.Round(p.Reviews.Average(r => r.Rating), 1) : 0,
        p.Reviews.Count,
        p.CreatedAt
    );

    private static string GenerateSlug(string name) =>
        name.ToLower().Replace(" ", "-").Replace("/", "-").Replace("(", "").Replace(")", "")
            .Replace(",", "").Replace(".", "").Trim('-');
}
