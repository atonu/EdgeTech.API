using System.Text.Json;
using EdgeTech.API.Data;
using EdgeTech.API.Models;
using MongoDB.Driver;

namespace EdgeTech.API.Services;

public record LineRequest(int Id, int Quantity);

public record UnavailableLine(string Kind, int Id, string Name);

/// <summary>Order lines at today's prices, plus anything that cannot be ordered right now.</summary>
public class OrderLines
{
    public List<OrderItem> Items { get; } = [];
    public List<OrderPackage> Packages { get; } = [];
    public List<OrderService> Services { get; } = [];
    public List<UnavailableLine> Unavailable { get; } = [];

    public decimal GoodsTotal => Items.Sum(i => i.UnitPrice * i.Quantity)
        + Packages.Sum(p => p.PackagePrice * p.Quantity)
        + Services.Sum(s => s.UnitPrice * s.Quantity);

    public string UnavailableMessage =>
        $"Not available to order right now: {string.Join(", ", Unavailable.Select(u => u.Name).Distinct())}. Please remove it from your cart, or call us.";
}

/// <summary>Prices and stock for orders. Used by the checkout quote, new orders, payment retries and late payments.</summary>
public class OrderLinesService(MongoDbContext db)
{
    public async Task<OrderLines> BuildAsync(IEnumerable<LineRequest> items, IEnumerable<LineRequest> packages, IEnumerable<LineRequest> services)
    {
        var itemQuantities = Merge(items);
        var packageQuantities = Merge(packages);
        var serviceQuantities = Merge(services);
        var lines = new OrderLines();

        var packageIds = packageQuantities.Keys.ToList();
        var packageMap = (await db.Packages.Find(p => packageIds.Contains(p.Id)).ToListAsync()).ToDictionary(p => p.Id);
        var serviceIds = serviceQuantities.Keys.ToList();
        var serviceMap = (await db.Services.Find(s => serviceIds.Contains(s.Id)).ToListAsync()).ToDictionary(s => s.Id);
        var productIds = itemQuantities.Keys.Concat(packageMap.Values.SelectMany(p => p.Items).Select(i => i.ProductId)).Distinct().ToList();
        var productMap = (await db.Products.Find(p => productIds.Contains(p.Id)).ToListAsync()).ToDictionary(p => p.Id);

        foreach (var (id, quantity) in itemQuantities)
        {
            var product = productMap.GetValueOrDefault(id);
            if (!CanOrder(product)) lines.Unavailable.Add(new("product", id, product?.Name ?? $"Product #{id}"));
            if (product == null) continue;
            lines.Items.Add(new OrderItem
            {
                ProductId = id,
                Quantity = quantity,
                UnitPrice = product.DiscountPrice ?? product.Price,
                ProductSnapshot = JsonSerializer.Serialize(new { product.Name, product.SKU })
            });
        }

        foreach (var (id, quantity) in packageQuantities)
        {
            var package = packageMap.GetValueOrDefault(id);
            if (package is not { IsActive: true } || package.Items.Any(i => !CanOrder(productMap.GetValueOrDefault(i.ProductId))))
                lines.Unavailable.Add(new("package", id, package?.Name ?? $"Package #{id}"));
            if (package == null) continue;
            lines.Packages.Add(new OrderPackage
            {
                PackageId = package.Id,
                Name = package.Name,
                RegularPrice = package.RegularPrice,
                PackagePrice = package.PackagePrice,
                Quantity = quantity,
                Items = package.Items.Select(item =>
                {
                    var product = productMap.GetValueOrDefault(item.ProductId);
                    return new OrderPackageItem
                    {
                        ProductId = item.ProductId,
                        ProductName = product?.Name ?? "Unknown Product",
                        Quantity = item.Quantity,
                        UnitPrice = product == null ? 0m : product.DiscountPrice ?? product.Price
                    };
                }).ToList()
            });
        }

        foreach (var (id, quantity) in serviceQuantities)
        {
            var service = serviceMap.GetValueOrDefault(id);
            if (service is not { IsActive: true } || service.Price < 0) lines.Unavailable.Add(new("service", id, service?.Name ?? $"Service #{id}"));
            if (service == null) continue;
            lines.Services.Add(new OrderService
            {
                ServiceId = service.Id,
                Name = service.Name,
                ImageUrl = service.Images.FirstOrDefault(),
                UnitPrice = service.Price,
                Quantity = service.IsPerUnit ? quantity : 1,
                IsPerUnit = service.IsPerUnit
            });
        }

        return lines;
    }

    // Only the status decides: TBA, Call for price, Upcoming and Out of stock are blocked. The stock count never blocks an order.
    private static bool CanOrder(Product? product) => product is { IsActive: true, Availability: ProductAvailability.InStock };

    /// <summary>Takes an order's products out of stock.</summary>
    public async Task TakeStockAsync(Order order)
    {
        var quantities = ProductQuantities(order);
        var ids = quantities.Keys.ToList();
        var before = await db.Products.Find(p => ids.Contains(p.Id)).ToListAsync();

        // Orders can exceed stock. The count then goes below 0, so the stock page shows how many units are owed.
        foreach (var (productId, quantity) in quantities)
            await db.Products.UpdateOneAsync(p => p.Id == productId,
                Builders<Product>.Update.Inc(p => p.Stock, -quantity).Set(p => p.UpdatedAt, DateTime.UtcNow));

        // Stock that just reached 0 with this order becomes Out of stock. A product the admin
        // marked In stock while already at 0 keeps that status.
        var soldOutIds = before.Where(p => p.Stock > 0 && p.Stock - quantities[p.Id] <= 0).Select(p => p.Id).ToList();
        if (soldOutIds.Count > 0)
            await db.Products.UpdateManyAsync(p => soldOutIds.Contains(p.Id),
                Builders<Product>.Update.Set(p => p.Availability, ProductAvailability.OutOfStock));
    }

    /// <summary>Puts an order's products back.</summary>
    public async Task ReturnStockAsync(Order order, CancellationToken ct = default)
    {
        var quantities = ProductQuantities(order);
        foreach (var (productId, quantity) in quantities)
            await db.Products.UpdateOneAsync(p => p.Id == productId,
                Builders<Product>.Update.Inc(p => p.Stock, quantity).Set(p => p.UpdatedAt, DateTime.UtcNow), cancellationToken: ct);

        // Undo the automatic Out of stock that this order's stock decrement may have set.
        // ponytail: also flips an admin's manual Out of stock back if stock returns; rare, admin can re-set it.
        var ids = quantities.Keys.ToList();
        await db.Products.UpdateManyAsync(
            p => ids.Contains(p.Id) && p.Stock > 0 && p.Availability == ProductAvailability.OutOfStock,
            Builders<Product>.Update.Set(p => p.Availability, ProductAvailability.InStock), cancellationToken: ct);
    }

    /// <summary>
    /// Whether an order's products are already back in stock. Orders from before StockReturned existed
    /// put them back only when the payment gateway reported the payment as failed or cancelled.
    /// </summary>
    public static bool HasReturnedStock(Order order) =>
        order.StockReturned || order.PaymentStatus is PaymentStatus.Failed or PaymentStatus.Cancelled;

    /// <summary>Names of products in an order that are not In Stock now.</summary>
    public async Task<List<string>> UnavailableProductsAsync(Order order)
    {
        var ids = ProductQuantities(order).Keys.ToList();
        var products = await db.Products.Find(p => ids.Contains(p.Id)).ToListAsync();
        return ids.Select(id => products.FirstOrDefault(p => p.Id == id))
            .Where(p => !CanOrder(p)).Select(p => p?.Name ?? "a removed product").ToList();
    }

    // Once per product, even when it is bought alone and inside a package.
    private static Dictionary<int, int> ProductQuantities(Order order) => Merge(
        order.Items.Select(i => new LineRequest(i.ProductId, i.Quantity))
            .Concat(order.Packages.SelectMany(p => p.Items.Select(i => new LineRequest(i.ProductId, i.Quantity * p.Quantity)))));

    private static Dictionary<int, int> Merge(IEnumerable<LineRequest> lines) =>
        lines.Where(l => l.Quantity > 0).GroupBy(l => l.Id).ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));
}
