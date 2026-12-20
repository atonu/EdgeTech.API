using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EdgeTech.API.Data;
using EdgeTech.API.Models;
using EdgeTech.API.Models.DTOs;
using MongoDB.Driver;

namespace EdgeTech.API.Services;

public class SslCommerzOptions
{
    public string StoreId { get; set; } = string.Empty;
    public string StorePassword { get; set; } = string.Empty;
    public bool IsSandbox { get; set; }
    // Public base URL of this API: SSLCommerz posts success/fail/cancel/IPN here.
    public string CallbackBaseUrl { get; set; } = "http://localhost:5217";
    // Where the customer lands after the API has processed the callback.
    public string FrontendUrl { get; set; } = "http://localhost:3000";

    public string GatewayHost => IsSandbox ? "https://sandbox.sslcommerz.com" : "https://securepay.sslcommerz.com";
}

// Hosted-checkout integration (SSLCommerz v4): create session, validate via Validation API, update order.
public class SslCommerzService
{
    // Payment methods that go through SSLCommerz; everything else (cod) is settled offline.
    public static readonly HashSet<string> GatewayMethods = new(StringComparer.OrdinalIgnoreCase) { "card", "bkash", "emi" };

    private readonly HttpClient _http;
    private readonly SslCommerzOptions _opt;
    private readonly MongoDbContext _db;
    private readonly IMetaConversionQueue _metaQueue;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<SslCommerzService> _log;

    public SslCommerzService(HttpClient http, Microsoft.Extensions.Options.IOptions<SslCommerzOptions> opt, MongoDbContext db,
        IMetaConversionQueue metaQueue, IServiceScopeFactory scopes, ILogger<SslCommerzService> log)
    {
        _http = http;
        _opt = opt.Value;
        _db = db;
        _metaQueue = metaQueue;
        _scopes = scopes;
        _log = log;
    }

    public string FrontendUrl => _opt.FrontendUrl.TrimEnd('/');
    public bool IsConfigured => !string.IsNullOrWhiteSpace(_opt.StoreId) && !string.IsNullOrWhiteSpace(_opt.StorePassword);

    /// <summary>Step 1: create a transaction session. Returns GatewayPageURL, or null + reason on failure.</summary>
    public async Task<(string? GatewayUrl, string? Error)> CreateSessionAsync(Order order, CancellationToken ct = default)
    {
        if (!IsConfigured)
            return (null, "Online payment is not configured.");

        ShippingAddressDto? addr = null;
        try { addr = JsonSerializer.Deserialize<ShippingAddressDto>(order.ShippingAddress); } catch { }

        var productNames = order.Items.Select(i => ProductName(i.ProductSnapshot))
            .Concat(order.Packages.Select(p => p.Name))
            .Concat(order.Services.Select(s => s.Name))
            .Where(n => !string.IsNullOrWhiteSpace(n));
        var itemCount = order.Items.Sum(i => i.Quantity) + order.Packages.Sum(p => p.Quantity) + order.Services.Count;
        var cb = _opt.CallbackBaseUrl.TrimEnd('/') + "/api/payments/sslcommerz";

        var form = new Dictionary<string, string>
        {
            ["store_id"] = _opt.StoreId,
            ["store_passwd"] = _opt.StorePassword,
            ["total_amount"] = Money(order.TotalAmount),
            ["currency"] = "BDT",
            ["tran_id"] = order.OrderNumber!,
            ["success_url"] = cb + "/success",
            ["fail_url"] = cb + "/fail",
            ["cancel_url"] = cb + "/cancel",
            ["ipn_url"] = cb + "/ipn",
            ["cus_name"] = Cut(order.CustomerName, 50),
            ["cus_email"] = Cut(order.CustomerEmail, 50),
            ["cus_phone"] = Cut(order.CustomerPhone, 20),
            ["cus_add1"] = Cut(addr?.Address, 50),
            ["cus_city"] = Cut(addr?.City, 50),
            ["cus_state"] = Cut(addr?.State, 50),
            ["cus_postcode"] = Cut(string.IsNullOrWhiteSpace(addr?.PostalCode) ? "1000" : addr!.PostalCode, 30),
            ["cus_country"] = Cut(string.IsNullOrWhiteSpace(addr?.Country) ? "Bangladesh" : addr!.Country, 50),
            ["shipping_method"] = "NO",
            ["num_of_item"] = Math.Max(1, itemCount).ToString(CultureInfo.InvariantCulture),
            ["product_name"] = Cut(string.Join(",", productNames), 255),
            ["product_category"] = "Electronics",
            ["product_profile"] = "physical-goods",
            ["value_a"] = order.Id.ToString(CultureInfo.InvariantCulture),
        };

        if (order.IsEmi)
        {
            form["emi_option"] = "1";
            if (order.EmiTenureMonths is > 0)
                form["emi_selected_inst"] = order.EmiTenureMonths.Value.ToString(CultureInfo.InvariantCulture);
        }
        else
        {
            form["emi_option"] = "0";
        }

        try
        {
            using var res = await _http.PostAsync(_opt.GatewayHost + "/gwprocess/v4/api.php", new FormUrlEncodedContent(form), ct);
            var body = await res.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var status = Str(root, "status");
            var url = Str(root, "GatewayPageURL");
            if (string.Equals(status, "SUCCESS", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(url))
            {
                await _db.Orders.UpdateOneAsync(o => o.Id == order.Id, Builders<Order>.Update
                    .Set(o => o.TransactionId, order.OrderNumber)
                    .Set(o => o.GatewayReference, Str(root, "sessionkey"))
                    .Set(o => o.UpdatedAt, DateTime.UtcNow), cancellationToken: ct);
                return (url, null);
            }

            var reason = Str(root, "failedreason") ?? Str(root, "message") ?? "Payment gateway rejected the request.";
            _log.LogWarning("SSLCommerz session failed for {OrderNumber}: {Reason}", order.OrderNumber, reason);
            return (null, reason);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "SSLCommerz session request failed for {OrderNumber}", order.OrderNumber);
            return (null, "Could not reach the payment gateway.");
        }
    }

    /// <summary>Step 2: call the Validation API for val_id and mark the order paid if everything matches.
    /// Safe to call from both the IPN and the success redirect: only the first call updates the order.</summary>
    public async Task<Order?> ValidateAndApplyAsync(string? valId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(valId)) return null;

        var url = $"{_opt.GatewayHost}/validator/api/validationserverAPI.php?val_id={Uri.EscapeDataString(valId)}" +
                  $"&store_id={Uri.EscapeDataString(_opt.StoreId)}&store_passwd={Uri.EscapeDataString(_opt.StorePassword)}&v=1&format=json";
        JsonElement v;
        try
        {
            var body = await _http.GetStringAsync(url, ct);
            v = JsonDocument.Parse(body).RootElement.Clone();
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "SSLCommerz validation call failed for val_id {ValId}", valId);
            return null;
        }

        var status = Str(v, "status");
        var tranId = Str(v, "tran_id");
        if (status is not ("VALID" or "VALIDATED") || string.IsNullOrWhiteSpace(tranId))
        {
            _log.LogWarning("SSLCommerz validation rejected val_id {ValId}: status {Status}", valId, status);
            return null;
        }

        var order = await _db.Orders.Find(o => o.OrderNumber == tranId).FirstOrDefaultAsync(ct);
        if (order == null)
        {
            _log.LogWarning("SSLCommerz validated unknown tran_id {TranId}", tranId);
            return null;
        }

        // Security check points from the docs: amount and currency must match what we charged.
        var currency = Str(v, "currency_type") ?? Str(v, "currency");
        var amountText = Str(v, "currency_amount") ?? Str(v, "amount");
        if (!string.Equals(currency, "BDT", StringComparison.OrdinalIgnoreCase)
            || !decimal.TryParse(amountText, NumberStyles.Number, CultureInfo.InvariantCulture, out var paid)
            || paid != Math.Round(order.TotalAmount, 2))
        {
            _log.LogWarning("SSLCommerz amount/currency mismatch on {TranId}: {Amount} {Currency}, expected {Expected} BDT",
                tranId, amountText, currency, order.TotalAmount);
            return null;
        }

        var risky = Str(v, "risk_level") == "1";
        var now = DateTime.UtcNow;
        var update = Builders<Order>.Update
            .Set(o => o.PaymentStatus, PaymentStatus.Paid)
            .Set(o => o.TransactionId, tranId)
            .Set(o => o.GatewayReference, Str(v, "bank_tran_id") ?? valId)
            .Set(o => o.PaidAt, now)
            .Set(o => o.PaymentVerifiedAt, now)
            .Set(o => o.UpdatedAt, now);
        if (risky)
            // risk_level = 1: payment is in, but the order stays Placed until an admin verifies the customer.
            update = update.Set(o => o.AdminNotes,
                $"{order.AdminNotes}\n[SSLCommerz] HIGH RISK payment ({Str(v, "risk_title")}). Hold and verify the customer before processing.".Trim());
        else
            update = update.Set(o => o.Status, OrderStatus.Verified);

        // Only a still-pending order is updated, so IPN + success redirect never double-apply.
        var updated = await _db.Orders.FindOneAndUpdateAsync<Order>(
            o => o.Id == order.Id && o.PaymentStatus == PaymentStatus.Pending, update,
            new FindOneAndUpdateOptions<Order, Order> { ReturnDocument = ReturnDocument.After }, cancellationToken: ct);

        if (updated == null) // already processed by the other callback (or cancelled meanwhile): return current state
            return await _db.Orders.Find(o => o.Id == order.Id).FirstOrDefaultAsync(ct);

        if (updated.UserId != null)
            await _db.CartItems.DeleteManyAsync(ci => ci.UserId == updated.UserId, ct);

        _metaQueue.Enqueue(async token =>
        {
            using var scope = _scopes.CreateScope();
            var meta = scope.ServiceProvider.GetRequiredService<IMetaConversionsService>();
            await meta.SendPurchaseAsync(updated, token);
        });

        return updated;
    }

    /// <summary>Marks a pending gateway order failed/cancelled and puts its stock back. Runs once per order.</summary>
    public async Task<Order?> MarkUnpaidAsync(string? tranId, PaymentStatus status, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(tranId)) return null;

        var order = await _db.Orders.FindOneAndUpdateAsync<Order>(
            o => o.OrderNumber == tranId && o.PaymentStatus == PaymentStatus.Pending,
            Builders<Order>.Update
                .Set(o => o.PaymentStatus, status)
                .Set(o => o.Status, OrderStatus.Cancelled)
                .Set(o => o.UpdatedAt, DateTime.UtcNow),
            new FindOneAndUpdateOptions<Order, Order> { ReturnDocument = ReturnDocument.After }, cancellationToken: ct);

        if (order == null) return null;

        var quantities = new Dictionary<int, int>();
        foreach (var i in order.Items)
            quantities[i.ProductId] = quantities.GetValueOrDefault(i.ProductId) + i.Quantity;
        foreach (var p in order.Packages)
            foreach (var i in p.Items)
                quantities[i.ProductId] = quantities.GetValueOrDefault(i.ProductId) + i.Quantity * p.Quantity;

        foreach (var (productId, qty) in quantities)
            await _db.Products.UpdateOneAsync(p => p.Id == productId,
                Builders<Product>.Update.Inc(p => p.Stock, qty).Set(p => p.UpdatedAt, DateTime.UtcNow), cancellationToken: ct);

        // Undo the automatic Out of stock that this order's stock decrement may have set.
        // ponytail: also flips an admin's manual Out of stock back if stock returns; rare, admin can re-set it.
        var restoredIds = quantities.Keys.ToList();
        await _db.Products.UpdateManyAsync(
            p => restoredIds.Contains(p.Id) && p.Stock > 0 && p.Availability == ProductAvailability.OutOfStock,
            Builders<Product>.Update.Set(p => p.Availability, ProductAvailability.InStock), cancellationToken: ct);

        return order;
    }

    /// <summary>Checks verify_sign on a callback/IPN post: md5 of the verify_key fields plus md5(store_passwd), sorted by key.</summary>
    public bool IsSignatureValid(IFormCollection form)
    {
        var sign = form["verify_sign"].ToString();
        var keys = form["verify_key"].ToString();
        if (string.IsNullOrEmpty(sign) || string.IsNullOrEmpty(keys))
        {
            _log.LogWarning("SSLCommerz post for tran_id {TranId} has no verify_sign; fields: {Fields}",
                form["tran_id"].ToString(), string.Join(",", form.Keys));
            return false;
        }

        var data = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in keys.Split(',', StringSplitOptions.RemoveEmptyEntries))
            data[key] = form[key].ToString();
        data["store_passwd"] = Md5(_opt.StorePassword);

        var hash = Md5(string.Join("&", data.Select(kv => $"{kv.Key}={kv.Value}")));
        var ok = CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(hash), Encoding.ASCII.GetBytes(sign.ToLowerInvariant()));
        if (ok) _log.LogInformation("SSLCommerz verify_sign OK for tran_id {TranId}", form["tran_id"].ToString());
        else _log.LogWarning("SSLCommerz verify_sign mismatch for tran_id {TranId}", form["tran_id"].ToString());
        return ok;
    }

    private static string Md5(string s) => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(s)));
    private static string Money(decimal d) => Math.Round(d, 2).ToString("0.00", CultureInfo.InvariantCulture);
    private static string Cut(string? s, int max) => string.IsNullOrWhiteSpace(s) ? "N/A" : (s.Length <= max ? s : s[..max]);

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p)
            ? (p.ValueKind is JsonValueKind.Null ? null : p.ToString() is { Length: > 0 } s ? s : null)
            : null;

    private static string? ProductName(string? snapshot)
    {
        try { return snapshot == null ? null : JsonDocument.Parse(snapshot).RootElement.GetProperty("Name").GetString(); }
        catch { return null; }
    }
}
