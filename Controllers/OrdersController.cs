using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using EdgeTech.API.Data;
using EdgeTech.API.Models;
using EdgeTech.API.Models.DTOs;
using EdgeTech.API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Driver;

namespace EdgeTech.API.Controllers;

[ApiController]
[Route("api/orders")]
public class OrdersController : ControllerBase
{
    private readonly MongoDbContext _db;
    private readonly IIdGeneratorService _ids;
    private readonly IMetaConversionQueue _metaQueue;
    private readonly SslCommerzService _ssl;

    public OrdersController(MongoDbContext db, IIdGeneratorService ids, IMetaConversionQueue metaQueue, SslCommerzService ssl)
    {
        _db = db;
        _ids = ids;
        _metaQueue = metaQueue;
        _ssl = ssl;
    }

    private string? UserId => User.FindFirstValue(ClaimTypes.NameIdentifier);

    [HttpPost]
    [AllowAnonymous]
    public async Task<IActionResult> PlaceOrder([FromBody] PlaceOrderRequest req)
    {
        var userId = UserId;

        var packageRequests = (req.Packages ?? [])
            .Where(p => p.Quantity > 0)
            .ToList();
        var serviceRequests = (req.Services ?? [])
            .Where(s => s.Quantity > 0)
            .ToList();

        List<CartItem> cartItems;
        if (req.Items != null && req.Items.Count > 0)
        {
            cartItems = req.Items
                .Where(i => i.Quantity > 0)
                .Select(i => new CartItem { ProductId = i.ProductId, Quantity = i.Quantity, UserId = userId ?? "guest" })
                .ToList();
        }
        else if (userId != null && packageRequests.Count == 0 && serviceRequests.Count == 0)
        {
            // Only fall back to the persisted server cart when the client sent no explicit order lines.
            cartItems = await _db.CartItems.Find(ci => ci.UserId == userId).ToListAsync();
        }
        else
        {
            cartItems = [];
        }

        if (!cartItems.Any() && packageRequests.Count == 0 && serviceRequests.Count == 0)
            return BadRequest(new { message = "Cart is empty" });

        if ((req.Services ?? []).Any(s => s.Quantity < 1 || s.Quantity > 10000))
            return BadRequest(new { message = "Service quantity must be between 1 and 10,000." });

        var serviceIds = serviceRequests.Select(s => s.ServiceId).Distinct().ToList();
        var services = await _db.Services.Find(s => serviceIds.Contains(s.Id)).ToListAsync();
        var serviceMap = services.ToDictionary(s => s.Id);
        foreach (var serviceRequest in serviceRequests)
        {
            if (!serviceMap.TryGetValue(serviceRequest.ServiceId, out var service) || !service.IsActive)
                return BadRequest(new { message = $"Service #{serviceRequest.ServiceId} is no longer available." });
            if (service.Price < 0)
                return BadRequest(new { message = $"Service {service.Name} has an invalid price." });
        }

        // Resolve and validate the selected bundle packages.
        var packageIds = packageRequests.Select(p => p.PackageId).Distinct().ToList();
        var packages = await _db.Packages.Find(p => packageIds.Contains(p.Id)).ToListAsync();
        var packageMap = packages.ToDictionary(p => p.Id);

        foreach (var pr in packageRequests)
        {
            if (!packageMap.TryGetValue(pr.PackageId, out var pkg) || !pkg.IsActive)
                return BadRequest(new { message = $"Package #{pr.PackageId} is no longer available" });
        }

        // Aggregate the required quantity for every product across standalone items and package components,
        // so stock is validated (and decremented) once per product even when it appears in several places.
        var requiredQuantities = new Dictionary<int, int>();
        foreach (var ci in cartItems)
            requiredQuantities[ci.ProductId] = requiredQuantities.GetValueOrDefault(ci.ProductId) + ci.Quantity;
        foreach (var pr in packageRequests)
            foreach (var item in packageMap[pr.PackageId].Items)
                requiredQuantities[item.ProductId] = requiredQuantities.GetValueOrDefault(item.ProductId) + item.Quantity * pr.Quantity;

        var productIds = requiredQuantities.Keys.ToList();
        var products = await _db.Products.Find(p => productIds.Contains(p.Id)).ToListAsync();
        var productMap = products.ToDictionary(p => p.Id);

        var outOfStock = requiredQuantities
            .Where(kv => !productMap.ContainsKey(kv.Key)
                         || !productMap[kv.Key].IsActive
                         || productMap[kv.Key].Availability != ProductAvailability.InStock) // TBA, Call for price, Upcoming, Out of stock. The stock count never blocks an order.
            .Select(kv => new
            {
                ProductId = kv.Key,
                Name = productMap.ContainsKey(kv.Key) ? productMap[kv.Key].Name : "Unknown",
                requested = kv.Value,
                available = productMap.ContainsKey(kv.Key) ? productMap[kv.Key].Stock : 0,
                isActive = productMap.ContainsKey(kv.Key) && productMap[kv.Key].IsActive
            })
            .ToList();

        if (outOfStock.Any())
            return BadRequest(new { message = "Some items are out of stock or not available to order online", items = outOfStock });

        var orderId = await _ids.NextAsync("orders");

        var orderNumber = $"ET-{orderId:D6}";
        var standaloneTotal = cartItems.Sum(ci => (productMap[ci.ProductId].DiscountPrice ?? productMap[ci.ProductId].Price) * ci.Quantity);
        var packagesTotal = packageRequests.Sum(pr => packageMap[pr.PackageId].PackagePrice * pr.Quantity);
        var servicesTotal = serviceRequests.Sum(sr =>
        {
            var service = serviceMap[sr.ServiceId];
            var quantity = service.IsPerUnit ? sr.Quantity : 1;
            return service.Price * quantity;
        });
        var isCod = string.Equals(req.PaymentMethod, "cod", StringComparison.OrdinalIgnoreCase);
        // 1% cash on delivery charge, rounded to whole taka like the checkout page (Math.round).
        var codCharge = isCod ? CodChargeFor(standaloneTotal + packagesTotal + servicesTotal) : 0m;
        var totalAmount = standaloneTotal + packagesTotal + servicesTotal + codCharge;
        var payOnline = SslCommerzService.GatewayMethods.Contains(req.PaymentMethod ?? "");
        if (payOnline && !_ssl.IsConfigured)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Online payment is temporarily unavailable. Please choose Cash on Delivery." });
        if (payOnline && (totalAmount < 10m || totalAmount > 500000m))
            return BadRequest(new { message = "Online payment supports orders between 10 and 500,000 BDT. Please choose Cash on Delivery." });
        var isEmi = req.IsEmi || (req.PaymentMethod != null && req.PaymentMethod.Equals("emi", StringComparison.OrdinalIgnoreCase));
        var tenureMonths = req.EmiTenureMonths ?? (isEmi ? 12 : null);
        var monthlyAmount = isEmi && tenureMonths.HasValue && tenureMonths.Value > 0
            ? Math.Round(totalAmount / tenureMonths.Value, 2)
            : (decimal?)null;

        var order = new Order
        {
            Id = orderId,
            OrderNumber = orderNumber,
            UserId = userId,
            Status = OrderStatus.Placed,
            PaymentStatus = PaymentStatus.Pending,
            CustomerName = req.Customer.FullName,
            CustomerEmail = req.Customer.Email,
            CustomerPhone = req.Customer.Phone,
            IsGuestOrder = string.IsNullOrWhiteSpace(userId),
            ShippingAddress = JsonSerializer.Serialize(req.ShippingAddress),
            Notes = req.Notes,
            AdminNotes = null,
            PaymentMethod = req.PaymentMethod,
            Fbp = req.Fbp,
            Fbc = req.Fbc,
            GaClientId = req.GaClientId,
            Gclid = req.Gclid,
            ClientIp = Request.Headers["X-Forwarded-For"].FirstOrDefault()?.Split(',')[0].Trim()
                ?? HttpContext.Connection.RemoteIpAddress?.ToString(),
            UserAgent = Request.Headers.UserAgent.ToString(),
            IsEmi = isEmi,
            EmiTenureMonths = tenureMonths,
            EmiCompletedMonths = 0,
            EmiMonthlyAmount = monthlyAmount,
            EmiBank = req.EmiBank,
            TotalAmount = totalAmount,
            CodCharge = codCharge,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Items = [],
            Packages = [],
            Services = []
        };

        foreach (var ci in cartItems)
        {
            var product = productMap[ci.ProductId];
            order.Items.Add(new OrderItem
            {
                Id = await _ids.NextAsync("orderItems"),
                OrderId = orderId,
                ProductId = ci.ProductId,
                Quantity = ci.Quantity,
                UnitPrice = product.DiscountPrice ?? product.Price,
                ProductSnapshot = JsonSerializer.Serialize(new { product.Name, product.SKU })
            });
        }

        foreach (var pr in packageRequests)
        {
            var pkg = packageMap[pr.PackageId];
            order.Packages.Add(new OrderPackage
            {
                PackageId = pkg.Id,
                Name = pkg.Name,
                RegularPrice = pkg.RegularPrice,
                PackagePrice = pkg.PackagePrice,
                Quantity = pr.Quantity,
                Items = pkg.Items.Select(item => new OrderPackageItem
                {
                    ProductId = item.ProductId,
                    ProductName = productMap.GetValueOrDefault(item.ProductId)?.Name ?? "Unknown Product",
                    Quantity = item.Quantity,
                    UnitPrice = productMap.TryGetValue(item.ProductId, out var p) ? (p.DiscountPrice ?? p.Price) : 0m
                }).ToList()
            });
        }

        foreach (var sr in serviceRequests)
        {
            var service = serviceMap[sr.ServiceId];
            order.Services.Add(new OrderService
            {
                ServiceId = service.Id,
                Name = service.Name,
                ImageUrl = service.Images.FirstOrDefault(),
                UnitPrice = service.Price,
                Quantity = service.IsPerUnit ? sr.Quantity : 1,
                IsPerUnit = service.IsPerUnit
            });
        }

        // Decrement stock once per product using the aggregated totals.
        foreach (var (productId, quantity) in requiredQuantities)
        {
            await _db.Products.UpdateOneAsync(p => p.Id == productId,
                Builders<Product>.Update
                    .Inc(p => p.Stock, -quantity)
                    .Set(p => p.UpdatedAt, DateTime.UtcNow));
        }

        // Orders can exceed stock; keep the count at 0 rather than negative.
        await _db.Products.UpdateManyAsync(
            p => productIds.Contains(p.Id) && p.Stock < 0,
            Builders<Product>.Update.Set(p => p.Stock, 0));

        // Stock that just reached 0 with this order becomes Out of stock. A product the admin
        // marked In stock while already at 0 keeps that status.
        var soldOutIds = requiredQuantities
            .Where(kv => productMap[kv.Key].Stock > 0 && productMap[kv.Key].Stock - kv.Value <= 0)
            .Select(kv => kv.Key).ToList();
        if (soldOutIds.Count > 0)
            await _db.Products.UpdateManyAsync(
                p => soldOutIds.Contains(p.Id),
                Builders<Product>.Update.Set(p => p.Availability, ProductAvailability.OutOfStock));

        order.InvoiceToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        await _db.Orders.InsertOneAsync(order);

        if (string.Equals(req.PaymentMethod, "cod", StringComparison.OrdinalIgnoreCase))
        {
            order.PaymentStatus = PaymentStatus.Paid;
            order.PaidAt ??= DateTime.UtcNow;
            order.PaymentVerifiedAt ??= DateTime.UtcNow;
            _metaQueue.Enqueue(async ct =>
            {
                using var scope = HttpContext.RequestServices.CreateScope();
                var meta = scope.ServiceProvider.GetRequiredService<IMetaConversionsService>();
                await meta.SendPurchaseAsync(order, ct);
            });
        }

        if (payOnline)
        {
            // Step 1 of SSLCommerz: create the session; the cart is cleared only once payment is validated.
            var (gatewayUrl, error) = await _ssl.CreateSessionAsync(order);
            if (gatewayUrl == null)
            {
                await _ssl.MarkUnpaidAsync(order.OrderNumber, PaymentStatus.Failed); // releases the stock again
                return StatusCode(StatusCodes.Status502BadGateway, new { message = $"Could not start online payment: {error}" });
            }
            return Ok(new { orderId = order.Id, orderNumber = order.OrderNumber, invoiceToken = order.InvoiceToken, gatewayUrl });
        }

        if (userId != null && (cartItems.Count > 0 || packageRequests.Count > 0))
            await _db.CartItems.DeleteManyAsync(ci => ci.UserId == userId);

        return Ok(new { orderId = order.Id, orderNumber = order.OrderNumber, invoiceToken = order.InvoiceToken });
    }

    // Manual override for admins. Customer payments are confirmed only through the SSLCommerz validation API.
    [HttpPost("{id}/payment/verify")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> VerifyPayment(int id, [FromBody] VerifyPaymentRequest req)
    {
        var order = await _db.Orders.Find(o => o.Id == id).FirstOrDefaultAsync();
        if (order == null)
            return NotFound(new { message = "Order not found" });

        if (order.CapiSent || order.PaymentStatus == PaymentStatus.Paid)
            return Ok(new { status = "already_verified", orderId = order.Id, orderNumber = order.OrderNumber });

        var isSuccessful = req.IsSuccessful && (req.PaidAmount is null || req.PaidAmount.Value >= Math.Min(order.TotalAmount, order.TotalAmount));

        if (!isSuccessful)
        {
            order.PaymentStatus = PaymentStatus.Failed;
            order.UpdatedAt = DateTime.UtcNow;
            await _db.Orders.ReplaceOneAsync(o => o.Id == id, order);
            return Ok(new { status = "failed", orderId = order.Id, orderNumber = order.OrderNumber, message = req.Message ?? "Payment was rejected." });
        }

        order.PaymentMethod ??= req.PaymentMethod;
        order.TransactionId ??= req.TransactionId;
        order.GatewayReference ??= req.GatewayReference;
        order.PaymentStatus = PaymentStatus.Paid;
        order.PaidAt ??= DateTime.UtcNow;
        order.PaymentVerifiedAt = DateTime.UtcNow;
        order.Status = OrderStatus.Verified;
        order.UpdatedAt = DateTime.UtcNow;

        await _db.Orders.ReplaceOneAsync(o => o.Id == id, order);

        _metaQueue.Enqueue(async ct =>
        {
            using var scope = HttpContext.RequestServices.CreateScope();
            var meta = scope.ServiceProvider.GetRequiredService<IMetaConversionsService>();
            await meta.SendPurchaseAsync(order, ct);
        });

        return Ok(new { status = "verified", orderId = order.Id, orderNumber = order.OrderNumber });
    }

    [HttpGet]
    [Authorize]
    public async Task<IActionResult> GetMyOrders()
    {
        if (UserId == null) return Unauthorized();

        var orders = await _db.Orders.Find(o => o.UserId == UserId)
            .SortByDescending(o => o.CreatedAt)
            .ToListAsync();

        return Ok(await MapOrdersToDtos(orders));
    }

    // Invoice for the order just placed: works for guests, gated by the token returned from PlaceOrder.
    [HttpGet("invoice")]
    [AllowAnonymous]
    public async Task<IActionResult> GetInvoiceOrder([FromQuery] string orderNumber, [FromQuery] string token)
    {
        if (string.IsNullOrWhiteSpace(orderNumber) || string.IsNullOrWhiteSpace(token)) return NotFound();
        var number = orderNumber.Trim().TrimStart('#');
        var order = await _db.Orders.Find(o => o.OrderNumber == number).FirstOrDefaultAsync();
        if (order?.InvoiceToken == null
            || !CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(order.InvoiceToken), System.Text.Encoding.UTF8.GetBytes(token.Trim())))
            return NotFound();

        var dto = (await MapOrdersToDtos([order])).First();
        return Ok(dto with { AdminNotes = null });
    }

    [HttpGet("{id}")]
    [Authorize]
    public async Task<IActionResult> GetOrder(int id)
    {
        var userId = UserId;
        if (userId == null) return Unauthorized();

        var isAdmin = User.IsInRole("Admin");
        var order = await _db.Orders.Find(o => o.Id == id).FirstOrDefaultAsync();
        if (order == null) return NotFound();
        if (!isAdmin && order.UserId != userId) return NotFound();

        var dtos = await MapOrdersToDtos([order]);
        return Ok(dtos.First());
    }

    [HttpGet("all")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> GetAllOrders([FromQuery] string? search, [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var filter = Builders<Order>.Filter.Empty;
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            var textFilter = Builders<Order>.Filter.Or(
                Builders<Order>.Filter.Regex(o => o.CustomerName, new MongoDB.Bson.BsonRegularExpression(term, "i")),
                Builders<Order>.Filter.Regex(o => o.CustomerEmail, new MongoDB.Bson.BsonRegularExpression(term, "i")),
                Builders<Order>.Filter.Regex(o => o.CustomerPhone, new MongoDB.Bson.BsonRegularExpression(term, "i")),
                Builders<Order>.Filter.Regex(o => o.OrderNumber, new MongoDB.Bson.BsonRegularExpression(term, "i")),
                Builders<Order>.Filter.Regex(o => o.ShippingAddress, new MongoDB.Bson.BsonRegularExpression(term, "i")),
                Builders<Order>.Filter.Regex(o => o.Notes, new MongoDB.Bson.BsonRegularExpression(term, "i")),
                Builders<Order>.Filter.Regex(o => o.AdminNotes, new MongoDB.Bson.BsonRegularExpression(term, "i"))
            );
            filter = int.TryParse(term, out var orderId)
                ? Builders<Order>.Filter.Or(textFilter, Builders<Order>.Filter.Eq(o => o.Id, orderId))
                : textFilter;
        }

        var total = (int)await _db.Orders.CountDocumentsAsync(filter);
        var orders = await _db.Orders.Find(filter)
            .SortByDescending(o => o.CreatedAt)
            .Skip((page - 1) * pageSize)
            .Limit(pageSize)
            .ToListAsync();

        var dtos = await MapOrdersToDtos(orders);
        return Ok(new PagedResult<OrderDto>(dtos, total, page, pageSize, (int)Math.Ceiling((double)total / pageSize)));
    }

    [HttpPut("{id}/status")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> UpdateStatus(int id, [FromBody] UpdateOrderStatusRequest req)
    {
        var update = Builders<Order>.Update
            .Set(o => o.Status, req.Status)
            .Set(o => o.UpdatedAt, DateTime.UtcNow);
        var filter = Builders<Order>.Filter.Eq(o => o.Id, id);

        var result = await _db.Orders.FindOneAndUpdateAsync(filter, update, new FindOneAndUpdateOptions<Order, Order>
        {
            ReturnDocument = ReturnDocument.After
        });

        if (result == null) return NotFound();
        return Ok(new { status = result.Status.ToString() });
    }

    [HttpPut("{id}/admin")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> UpdateOrderAdmin(int id, [FromBody] UpdateOrderAdminRequest req)
    {
        var adminNotes = req.AdminNotes ?? req.Notes;
        var update = Builders<Order>.Update
            .Set(o => o.Status, req.Status)
            .Set(o => o.AdminNotes, adminNotes)
            .Set(o => o.UpdatedAt, DateTime.UtcNow);

        if (req.Notes != null)
        {
            update = update.Set(o => o.Notes, req.Notes);
        }

        if (req.EmiCompletedMonths.HasValue)
        {
            update = update.Set(o => o.EmiCompletedMonths, req.EmiCompletedMonths.Value);
        }

        if (req.EmiTenureMonths.HasValue)
        {
            update = update.Set(o => o.EmiTenureMonths, req.EmiTenureMonths.Value);
        }

        var filter = Builders<Order>.Filter.Eq(o => o.Id, id);

        var result = await _db.Orders.FindOneAndUpdateAsync(filter, update, new FindOneAndUpdateOptions<Order, Order>
        {
            ReturnDocument = ReturnDocument.After
        });

        if (result == null) return NotFound();
        return Ok(new {
            status = result.Status.ToString(),
            notes = result.Notes,
            adminNotes = result.AdminNotes,
            isEmi = result.IsEmi,
            emiCompletedMonths = result.EmiCompletedMonths,
            emiTenureMonths = result.EmiTenureMonths,
            emiMonthlyAmount = result.EmiMonthlyAmount
        });
    }

    private async Task<List<OrderDto>> MapOrdersToDtos(IEnumerable<Order> orders)
    {
        var orderList = orders.ToList();
        var productIds = orderList
            .SelectMany(o => o.Items.Select(i => i.ProductId)
                .Concat(o.Packages.SelectMany(pkg => pkg.Items.Select(pi => pi.ProductId))))
            .Distinct()
            .ToList();
        var products = await _db.Products.Find(p => productIds.Contains(p.Id)).ToListAsync();
        var productMap = products.ToDictionary(p => p.Id);

        string? ImageFor(int productId) =>
            productMap.GetValueOrDefault(productId)?.Images.FirstOrDefault(img => img.IsPrimary)?.ImageUrl
                ?? productMap.GetValueOrDefault(productId)?.Images.FirstOrDefault()?.ImageUrl;

        return orderList.Select(o =>
        {
            ShippingAddressDto address;
            try
            {
                address = JsonSerializer.Deserialize<ShippingAddressDto>(o.ShippingAddress) ??
                    new ShippingAddressDto("", "", "", "", "", "", "");
            }
            catch
            {
                address = new ShippingAddressDto("", "", "", "", "", "", "");
            }

            var orderNumber = !string.IsNullOrWhiteSpace(o.OrderNumber) ? o.OrderNumber : $"ET-{o.Id:D6}";

            return new OrderDto(
                o.Id,
                orderNumber,
                o.Status,
                o.TotalAmount,
                new CustomerInfoDto(o.CustomerName, o.CustomerEmail, o.CustomerPhone),
                address,
                o.Notes,
                o.AdminNotes,
                o.PaymentMethod,
                o.CreatedAt,
                o.Items.Select(i => new OrderItemDto(
                    i.Id,
                    i.ProductId,
                    productMap.GetValueOrDefault(i.ProductId)?.Name ?? "Unknown Product",
                    ImageFor(i.ProductId),
                    i.UnitPrice,
                    i.Quantity
                )).ToList(),
                o.IsEmi,
                o.EmiTenureMonths,
                o.EmiCompletedMonths,
                o.EmiMonthlyAmount,
                o.EmiBank,
                o.Packages.Select(pkg => new OrderPackageDto(
                    pkg.PackageId,
                    pkg.Name,
                    pkg.RegularPrice,
                    pkg.PackagePrice,
                    pkg.Quantity,
                    pkg.Items.Select(pi => new OrderPackageItemDto(
                        pi.ProductId,
                        pi.ProductName,
                        ImageFor(pi.ProductId),
                        pi.Quantity,
                        pi.UnitPrice
                    )).ToList()
                )).ToList(),
                o.Services.Select(service => new OrderServiceDto(
                    service.ServiceId,
                    service.Name,
                    service.ImageUrl,
                    service.UnitPrice,
                    service.Quantity,
                    service.IsPerUnit
                )).ToList(),
                o.CodCharge,
                o.PaymentStatus
            );
        }).ToList();
    }

    internal static decimal CodChargeFor(decimal goodsTotal) =>
        Math.Round(goodsTotal * 0.01m, 0, MidpointRounding.AwayFromZero);
}
