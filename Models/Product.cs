using System.Text.Json;
using MongoDB.Bson.Serialization.Attributes;

namespace EdgeTech.API.Models;

[BsonIgnoreExtraElements]
public class Product
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? ShortDescription { get; set; }
    public decimal Price { get; set; }
    public decimal? DiscountPrice { get; set; }
    public string? SKU { get; set; }
    // Can go below 0: -3 means three units are sold that you do not have yet.
    public int Stock { get; set; }
    public int? LowStockLevel { get; set; } // null: AdminStockController.DefaultLowStockLevel
    // Shown to customers as-is; the admin's choice always wins. An order that takes stock to 0 sets OutOfStock,
    // and a cancelled order that puts stock back sets InStock again (OrderLinesService).
    public ProductAvailability Availability { get; set; } = ProductAvailability.InStock;
    public bool IsFeatured { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    // FK
    public int CategoryId { get; set; }
    public int BrandId { get; set; }

    // Navigation
    public Category Category { get; set; } = null!;
    public Brand Brand { get; set; } = null!;
    public ICollection<ProductImage> Images { get; set; } = [];
    public ICollection<ProductSpecification> Specifications { get; set; } = [];
    public ICollection<OrderItem> OrderItems { get; set; } = [];
    public ICollection<CartItem> CartItems { get; set; } = [];
    public ICollection<WishlistItem> WishlistItems { get; set; } = [];
    public ICollection<RecentlyViewed> RecentlyViewedBy { get; set; } = [];
    public ICollection<PackageComponent> PackageComponents { get; set; } = [];
    public ICollection<Review> Reviews { get; set; } = [];
}

// Stored as ints; InStock = 0 so existing products without the field read as In Stock.
public enum ProductAvailability
{
    InStock = 0,
    TBA = 1,
    CallForPrice = 2,
    Upcoming = 3,
    OutOfStock = 4
}
