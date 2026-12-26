using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using EdgeTech.API.Data;
using EdgeTech.API.Models;
using EdgeTech.API.Models.DTOs;
using EdgeTech.API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using MongoDB.Driver;

namespace EdgeTech.API.Controllers;

[ApiController]
[Route("api/orders")]
public class OrdersController : ControllerBase
{
    private readonly MongoDbContext _db;
    private readonly IIdGeneratorService _ids;
    private readonly OrderLinesService _lines;
    private readonly SslCommerzService _ssl;
    private readonly DeliveryOptions _delivery;

    public OrdersController(MongoDbContext db, IIdGeneratorService ids, OrderLinesService lines, SslCommerzService ssl, IOptions<DeliveryOptions> delivery)
    {
        _db = db;
        _ids = ids;
        _lines = lines;
        _ssl = ssl;
        _delivery = delivery.Value;
    }

    private string? UserId => User.FindFirstValue(ClaimTypes.NameIdentifier);

    private static bool IsCod(string? method) => string.Equals(method, "cod", StringComparison.OrdinalIgnoreCase);

    /// <summary>Today's price and availability for a cart. The checkout shows these instead of the prices saved in the browser.</summary>
    [HttpPost("quote")]
    [AllowAnonymous]
    public async Task<IActionResult> Quote([FromBody] QuoteRequest req)
    {
        var lines = await _lines.BuildAsync(
            (req.Items ?? []).Select(i => new LineRequest(i.ProductId, i.Quantity)),
            (req.Packages ?? []).Select(p => new LineRequest(p.PackageId, p.Quantity)),
            (req.Services ?? []).Select(s => new LineRequest(s.ServiceId, s.Quantity)));
        return Ok(new
        {
            items = lines.Items.Select(i => new { i.ProductId, i.UnitPrice }),
            packages = lines.Packages.Select(p => new { p.PackageId, p.PackagePrice }),
            unavailable = lines.Unavailable
        });
    }

    [HttpPost]
    [AllowAnonymous]
    public async Task<IActionResult> PlaceOrder([FromBody] PlaceOrderRequest req)
    {
        var userId = UserId;
        var packageRequests = (req.Packages ?? []).Where(p => p.Quantity > 0).ToList();
        var serviceRequests = req.Services ?? [];
        if (serviceRequests.Any(s => s.Quantity < 1 || s.Quantity > 10000))
            return BadRequest(new { message = "Service quantity must be between 1 and 10,000." });

        var itemRequests = (req.Items ?? []).Where(i => i.Quantity > 0).Select(i => new LineRequest(i.ProductId, i.Quantity)).ToList();
        // Only fall back to the persisted server cart when the client sent no explicit order lines.
        if (req.Items is not { Count: > 0 } && userId != null && packageRequests.Count == 0 && serviceRequests.Count == 0)
            itemRequests = (await _db.CartItems.Find(ci => ci.UserId == userId).ToListAsync()).Select(ci => new LineRequest(ci.ProductId, ci.Quantity)).ToList();

        if (itemRequests.Count == 0 && packageRequests.Count == 0 && serviceRequests.Count == 0)
            return BadRequest(new { message = "Cart is empty" });

        var lines = await _lines.BuildAsync(itemRequests,
            packageRequests.Select(p => new LineRequest(p.PackageId, p.Quantity)),
            serviceRequests.Select(s => new LineRequest(s.ServiceId, s.Quantity)));
        if (lines.Unavailable.Count > 0)
            return BadRequest(new { message = lines.UnavailableMessage, unavailable = lines.Unavailable });

        var order = new Order
        {
            UserId = userId,
            Status = OrderStatus.Placed,
            PaymentStatus = PaymentStatus.Pending,
            CustomerName = req.Customer.FullName,
            CustomerEmail = req.Customer.Email,
            CustomerPhone = req.Customer.Phone,
            IsGuestOrder = string.IsNullOrWhiteSpace(userId),
            ShippingAddress = JsonSerializer.Serialize(req.ShippingAddress),
            Notes = req.Notes,
            Fbp = req.Fbp,
            Fbc = req.Fbc,
            GaClientId = req.GaClientId,
            Gclid = req.Gclid,
            ClientIp = Request.Headers["X-Forwarded-For"].FirstOrDefault()?.Split(',')[0].Trim()
                ?? HttpContext.Connection.RemoteIpAddress?.ToString(),
            UserAgent = Request.Headers.UserAgent.ToString(),
            // Services alone are not shipped. A request without an area comes from a page opened before areas
            // existed: it showed no charge, so none is added and staff confirm it by phone.
            DeliveryArea = lines.Items.Count > 0 || lines.Packages.Count > 0 ? req.DeliveryArea : null
        };
        ApplyLinesAndTotals(order, lines, req.PaymentMethod, req.IsEmi, req.EmiTenureMonths, req.EmiBank);

        var problem = PaymentProblem(order, req.ExpectedTotal);
        if (problem != null) return problem;

        order.Id = await _ids.NextAsync("orders");
        order.OrderNumber = $"ET-{order.Id:D6}";
        order.InvoiceToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        await NumberItemsAsync(order);
        await _lines.TakeStockAsync(order);
        await _db.Orders.InsertOneAsync(order);

        if (req.LeadId is { } leadId)
        {
            var lead = leadId.ToString("N");
            await _db.Leads.DeleteOneAsync(l => l.Id == lead); // the checkout was finished
        }

        return await StartPaymentAsync(order);
    }

    /// <summary>What a buyer needs to pay again for an order whose online payment failed, at today's prices.</summary>
    [HttpGet("{orderNumber}/retry")]
    [AllowAnonymous]
    public async Task<IActionResult> GetRetry(string orderNumber, [FromQuery] string? token)
    {
        var order = await FindForBuyerAsync(orderNumber, token);
        if (order == null) return NotFound();
        if (order.PaymentStatus == PaymentStatus.Paid) return Ok(new { state = "paid", order.OrderNumber });
        if (!CanRetry(order) && !CanPayCashOrderOnline(order)) return Ok(new { state = "closed", order.OrderNumber });

        var lines = await CurrentLinesAsync(order);
        // A cash order keeps the delivery charge it was placed with; PayCashOrderOnlineAsync charges exactly that.
        var delivery = CanPayCashOrderOnline(order) ? order.DeliveryCharge : order.DeliveryArea is { } area ? _delivery.ChargeFor(area) : 0m;
        return Ok(new
        {
            state = "open",
            order.OrderNumber,
            lines = lines.Items.Select(i => new { name = SslCommerzService.ProductName(i.ProductSnapshot), i.Quantity, total = i.UnitPrice * i.Quantity })
                .Concat(lines.Packages.Select(p => new { name = (string?)p.Name, p.Quantity, total = p.PackagePrice * p.Quantity }))
                .Concat(lines.Services.Select(s => new { name = (string?)s.Name, s.Quantity, total = s.UnitPrice * s.Quantity })),
            lines.GoodsTotal,
            deliveryCharge = delivery,
            codCharge = CodChargeFor(lines.GoodsTotal),
            order.PaymentMethod,
            unavailable = lines.Unavailable.Select(u => u.Name).Distinct()
        });
    }

    /// <summary>Reopens the same order to pay online again, or switches it to cash on delivery.</summary>
    [HttpPost("{orderNumber}/retry")]
    [AllowAnonymous]
    public async Task<IActionResult> Retry(string orderNumber, [FromBody] RetryPaymentRequest req)
    {
        var order = await FindForBuyerAsync(orderNumber, req.Token);
        if (order == null) return NotFound(new { message = "Order not found" });
        if (order.PaymentStatus == PaymentStatus.Paid)
            return Conflict(new { code = "paid", message = "This order is already paid." });
        if (CanPayCashOrderOnline(order)) return await PayCashOrderOnlineAsync(order, req);
        if (!CanRetry(order))
            return Conflict(new { code = "closed", message = "This order can no longer be paid. Please place a new order." });

        var lines = await CurrentLinesAsync(order);
        if (lines.Unavailable.Count > 0)
            return BadRequest(new { message = lines.UnavailableMessage, unavailable = lines.Unavailable });

        var (oldPayment, oldStatus, oldUpdated) = (order.PaymentStatus, order.Status, order.UpdatedAt);
        var stockWasReturned = OrderLinesService.HasReturnedStock(order);
        // Orders from before attempts were recorded: keep what the first attempt was asked to charge.
        if (order.PaymentAttempts.Count == 0 && order.TransactionId != null)
            order.PaymentAttempts.Add(new PaymentAttempt { TranId = order.TransactionId, Method = order.PaymentMethod ?? "", Amount = Math.Round(order.TotalAmount, 2), CreatedAt = order.CreatedAt });

        ApplyLinesAndTotals(order, lines, req.PaymentMethod, false, req.EmiTenureMonths, req.EmiBank);
        var problem = PaymentProblem(order, req.ExpectedTotal);
        if (problem != null) return problem;

        order.Status = OrderStatus.Placed;
        order.PaymentStatus = PaymentStatus.Pending;
        order.StockReturned = false;
        if (IsCod(order.PaymentMethod)) order.TransactionId = null; // a late "failed" report must not cancel a cash order
        order.UpdatedAt = DateTime.UtcNow;
        await NumberItemsAsync(order);

        var saved = await _db.Orders.ReplaceOneAsync(o => o.Id == order.Id
            && o.PaymentStatus == oldPayment && o.Status == oldStatus && o.UpdatedAt == oldUpdated, order);
        if (saved.MatchedCount == 0)
            return Conflict(new { code = "changed", message = "This order was just updated. Please check it again." });

        if (stockWasReturned) await _lines.TakeStockAsync(order);
        return await StartPaymentAsync(order);
    }

    // The buyer proves the order is theirs with the token from PlaceOrder, or by being signed in.
    private async Task<Order?> FindForBuyerAsync(string orderNumber, string? token)
    {
        var number = orderNumber.Trim().TrimStart('#');
        var order = await _db.Orders.Find(o => o.OrderNumber == number).FirstOrDefaultAsync();
        if (order == null) return null;
        return TokenMatches(order, token) || (UserId != null && order.UserId == UserId) ? order : null;
    }

    private static bool TokenMatches(Order order, string? token) =>
        order.InvoiceToken != null && !string.IsNullOrWhiteSpace(token)
        && CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(order.InvoiceToken), System.Text.Encoding.UTF8.GetBytes(token.Trim()));

    // A cash on delivery order not yet delivered or cancelled can be paid online instead.
    private static bool CanPayCashOrderOnline(Order order) =>
        IsCod(order.PaymentMethod) && order.PaymentStatus == PaymentStatus.Pending
        && order.Status is OrderStatus.Placed or OrderStatus.Verified or OrderStatus.InProgress;

    /// <summary>
    /// Sends a cash on delivery order to the gateway without changing it: the order stays cash on delivery, with its
    /// status and stock, until SSLCommerz validates the payment. Validation then switches the method and drops the
    /// COD charge. A failed or abandoned attempt leaves the cash order as it was (see MarkUnpaidAsync).
    /// </summary>
    private async Task<IActionResult> PayCashOrderOnlineAsync(Order order, RetryPaymentRequest req)
    {
        if (IsCod(req.PaymentMethod)) return Ok(new { orderId = order.Id, orderNumber = order.OrderNumber, invoiceToken = order.InvoiceToken });
        if (!SslCommerzService.GatewayMethods.Contains(req.PaymentMethod ?? ""))
            return BadRequest(new { message = "Please choose a payment method." });

        // In memory only, so the gateway is asked for the online total. Nothing here is saved on the order.
        // ponytail: EMI tenure and bank are sent to the gateway but not kept on the order; admin sees the [Payment] note.
        var online = order.TotalAmount - order.CodCharge;
        order.PaymentMethod = req.PaymentMethod;
        order.TotalAmount = online;
        order.CodCharge = 0;
        order.IsEmi = string.Equals(req.PaymentMethod, "emi", StringComparison.OrdinalIgnoreCase);
        order.EmiTenureMonths = order.IsEmi ? req.EmiTenureMonths ?? 12 : null;
        var problem = PaymentProblem(order, req.ExpectedTotal);
        if (problem != null) return problem;

        var (gatewayUrl, error) = await _ssl.CreateSessionAsync(order);
        if (gatewayUrl == null)
            return StatusCode(StatusCodes.Status502BadGateway, new { message = $"Could not start online payment: {error}" });
        return Ok(new { orderId = order.Id, orderNumber = order.OrderNumber, invoiceToken = order.InvoiceToken, gatewayUrl });
    }

    // Online orders for 7 days: unpaid ones the gateway reported, and ones left open at the gateway.
    // An order that staff cancelled is still Pending, so it stays closed.
    private static bool CanRetry(Order order) =>
        SslCommerzService.GatewayMethods.Contains(order.PaymentMethod ?? "")
        && order.CreatedAt > DateTime.UtcNow.AddDays(-7)
        && (order.Status == OrderStatus.Cancelled
            ? order.PaymentStatus is PaymentStatus.Failed or PaymentStatus.Cancelled
            : order.Status == OrderStatus.Placed && order.PaymentStatus == PaymentStatus.Pending);

    // An order still waiting for payment holds its stock and keeps its prices. A cancelled one gave its stock back,
    // so it is checked and priced again.
    private async Task<OrderLines> CurrentLinesAsync(Order order)
    {
        if (order.Status == OrderStatus.Cancelled)
            return await _lines.BuildAsync(
                order.Items.Select(i => new LineRequest(i.ProductId, i.Quantity)),
                order.Packages.Select(p => new LineRequest(p.PackageId, p.Quantity)),
                order.Services.Select(s => new LineRequest(s.ServiceId, s.Quantity)));

        var lines = new OrderLines();
        lines.Items.AddRange(order.Items);
        lines.Packages.AddRange(order.Packages);
        lines.Services.AddRange(order.Services);
        return lines;
    }

    private void ApplyLinesAndTotals(Order order, OrderLines lines, string? paymentMethod, bool isEmi, int? emiTenureMonths, string? emiBank)
    {
        order.Items = lines.Items;
        order.Packages = lines.Packages;
        order.Services = lines.Services;
        order.PaymentMethod = paymentMethod;
        // 1% cash on delivery charge, rounded to whole taka like the checkout page (Math.round).
        order.CodCharge = IsCod(paymentMethod) ? CodChargeFor(lines.GoodsTotal) : 0m;
        order.DeliveryCharge = order.DeliveryArea is { } area ? _delivery.ChargeFor(area) : 0m;
        order.TotalAmount = lines.GoodsTotal + order.CodCharge + order.DeliveryCharge;
        order.IsEmi = isEmi || string.Equals(paymentMethod, "emi", StringComparison.OrdinalIgnoreCase);
        order.EmiTenureMonths = order.IsEmi ? emiTenureMonths ?? 12 : null;
        order.EmiMonthlyAmount = order.EmiTenureMonths is > 0 ? Math.Round(order.TotalAmount / order.EmiTenureMonths.Value, 2) : null;
        order.EmiBank = order.IsEmi ? emiBank : null;
    }

    private IActionResult? PaymentProblem(Order order, decimal? expectedTotal)
    {
        var payOnline = SslCommerzService.GatewayMethods.Contains(order.PaymentMethod ?? "");
        if (!payOnline && !IsCod(order.PaymentMethod))
            return BadRequest(new { message = "Please choose a payment method." });
        if (expectedTotal is { } expected && Math.Abs(expected - order.TotalAmount) >= 1m)
            return Conflict(new { code = "price_changed", message = $"A price has changed. The total is now {order.TotalAmount:N0} BDT. Please check it and order again.", total = order.TotalAmount });
        if (payOnline && !_ssl.IsConfigured)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Online payment is temporarily unavailable. Please choose Cash on Delivery." });
        if (payOnline && (order.TotalAmount < 10m || order.TotalAmount > 500000m))
            return BadRequest(new { message = "Online payment supports orders between 10 and 500,000 BDT. Please choose Cash on Delivery." });
        return null;
    }

    private async Task NumberItemsAsync(Order order)
    {
        foreach (var item in order.Items)
        {
            item.Id = await _ids.NextAsync("orderItems");
            item.OrderId = order.Id;
        }
    }

    private async Task<IActionResult> StartPaymentAsync(Order order)
    {
        if (!IsCod(order.PaymentMethod))
        {
            // Step 1 of SSLCommerz: create the session; the cart is cleared only once payment is validated.
            var (gatewayUrl, error) = await _ssl.CreateSessionAsync(order);
            if (gatewayUrl == null)
            {
                await _ssl.MarkUnpaidAsync(order.TransactionId, PaymentStatus.Failed); // releases the stock again
                // The order is saved, so the page can offer to pay again or switch to cash.
                return StatusCode(StatusCodes.Status502BadGateway, new
                {
                    message = $"Could not start online payment: {error}",
                    orderNumber = order.OrderNumber,
                    invoiceToken = order.InvoiceToken
                });
            }
            return Ok(new { orderId = order.Id, orderNumber = order.OrderNumber, invoiceToken = order.InvoiceToken, gatewayUrl });
        }

        _ssl.QueuePurchase(order);
        if (order.UserId != null && (order.Items.Count > 0 || order.Packages.Count > 0))
            await _db.CartItems.DeleteManyAsync(ci => ci.UserId == order.UserId);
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

        _ssl.QueuePurchase(order);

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

        return Ok((await MapOrdersToDtos(orders)).Select(dto => dto with { AdminNotes = null })); // staff only
    }

    // Invoice for the order just placed: works for guests, gated by the token returned from PlaceOrder.
    [HttpGet("invoice")]
    [AllowAnonymous]
    public async Task<IActionResult> GetInvoiceOrder([FromQuery] string orderNumber, [FromQuery] string token)
    {
        if (string.IsNullOrWhiteSpace(orderNumber) || string.IsNullOrWhiteSpace(token)) return NotFound();
        var number = orderNumber.Trim().TrimStart('#');
        var order = await _db.Orders.Find(o => o.OrderNumber == number).FirstOrDefaultAsync();
        if (order == null || !TokenMatches(order, token)) return NotFound();

        var dto = (await MapOrdersToDtos([order])).First();
        return Ok(dto with { AdminNotes = null });
    }

    /// <summary>
    /// Public order tracking. Order numbers run in sequence, so the phone number from checkout must match too.
    /// Returns only the status and what was ordered: no name, address, contact, prices or payment details.
    /// </summary>
    [HttpPost("track")]
    [AllowAnonymous]
    [EnableRateLimiting("leads")]
    public async Task<IActionResult> Track([FromBody] TrackOrderRequest req)
    {
        var phone = LastTenDigits(req.Phone);
        if (string.IsNullOrWhiteSpace(req.OrderNumber) || phone == null) return NotFound();
        var number = req.OrderNumber.Trim().TrimStart('#').ToUpperInvariant();
        if (!number.StartsWith("ET-")) number = "ET-" + number;
        var order = await _db.Orders.Find(o => o.OrderNumber == number).FirstOrDefaultAsync();
        // The same answer for an unknown order and a wrong phone, so neither can be probed.
        if (order == null || LastTenDigits(order.CustomerPhone) != phone) return NotFound();

        var productIds = order.Items.Select(i => i.ProductId)
            .Concat(order.Packages.SelectMany(p => p.Items.Select(i => i.ProductId))).Distinct().ToList();
        var images = (await _db.Products.Find(p => productIds.Contains(p.Id)).ToListAsync())
            .ToDictionary(p => p.Id, p => (p.Images.FirstOrDefault(img => img.IsPrimary) ?? p.Images.FirstOrDefault())?.ImageUrl);

        return Ok(new
        {
            order.OrderNumber,
            order.Status,
            // An online order still waiting for its payment is shown as such, not as simply "Placed".
            awaitingPayment = order.Status == OrderStatus.Placed && !IsCod(order.PaymentMethod) && order.PaymentStatus != PaymentStatus.Paid,
            order.CreatedAt,
            items = order.Items.Select(i => new { name = SslCommerzService.ProductName(i.ProductSnapshot) ?? "Product", imageUrl = images.GetValueOrDefault(i.ProductId), i.Quantity }),
            packages = order.Packages.Select(p => new
            {
                p.Name,
                p.Quantity,
                items = p.Items.Select(i => new { name = i.ProductName, imageUrl = images.GetValueOrDefault(i.ProductId), i.Quantity })
            }),
            services = order.Services.Select(s => new { s.Name, s.ImageUrl, s.Quantity })
        });
    }

    // ponytail: last 10 digits identify a Bangladeshi mobile (01XXXXXXXXX), whatever prefix was typed.
    private static string? LastTenDigits(string? phone)
    {
        var digits = new string((phone ?? "").Where(char.IsAsciiDigit).ToArray());
        return digits.Length >= 10 ? digits[^10..] : null;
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
        return Ok(isAdmin ? dtos.First() : dtos.First() with { AdminNotes = null });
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
        var result = await SaveWithStatusAsync(id, req.Status, Builders<Order>.Update.Set(o => o.UpdatedAt, DateTime.UtcNow));
        if (result == null) return NotFound();
        return Ok(new { status = result.Status.ToString() });
    }

    [HttpPut("{id}/admin")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> UpdateOrderAdmin(int id, [FromBody] UpdateOrderAdminRequest req)
    {
        var adminNotes = req.AdminNotes ?? req.Notes;
        var update = Builders<Order>.Update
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

        var result = await SaveWithStatusAsync(id, req.Status, update);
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

    /// <summary>
    /// Saves an admin's change. Cancelling puts the products back in stock, and reopening takes them out again.
    /// The old status is part of the filter, so two clicks on Save cannot move the stock twice.
    /// </summary>
    private async Task<Order?> SaveWithStatusAsync(int id, OrderStatus status, UpdateDefinition<Order> update)
    {
        for (var tries = 0; tries < 5; tries++)
        {
            var before = await _db.Orders.Find(o => o.Id == id).FirstOrDefaultAsync();
            if (before == null) return null;

            var returned = OrderLinesService.HasReturnedStock(before);
            var cancels = status == OrderStatus.Cancelled && before.Status != OrderStatus.Cancelled && !returned;
            var reopens = status != OrderStatus.Cancelled && before.Status == OrderStatus.Cancelled && returned;
            var change = update.Set(o => o.Status, status);
            if (cancels) change = change.Set(o => o.StockReturned, true);
            if (reopens)
            {
                change = change.Set(o => o.StockReturned, false);
                // Otherwise the order would still count as unpaid and its stock as returned.
                if (before.PaymentStatus is PaymentStatus.Failed or PaymentStatus.Cancelled)
                    change = change.Set(o => o.PaymentStatus, PaymentStatus.Pending);
            }

            var after = await _db.Orders.FindOneAndUpdateAsync<Order>(
                o => o.Id == id && o.Status == before.Status && o.PaymentStatus == before.PaymentStatus, change,
                new FindOneAndUpdateOptions<Order, Order> { ReturnDocument = ReturnDocument.After });
            if (after == null) continue; // changed meanwhile: look again

            if (cancels) await _lines.ReturnStockAsync(after);
            if (reopens) await _lines.TakeStockAsync(after);
            return after;
        }
        return null;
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
                o.PaymentStatus,
                o.DeliveryArea,
                o.DeliveryCharge
            );
        }).ToList();
    }

    internal static decimal CodChargeFor(decimal goodsTotal) =>
        Math.Round(goodsTotal * 0.01m, 0, MidpointRounding.AwayFromZero);
}
