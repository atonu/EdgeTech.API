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
    private readonly OrderLinesService _lines;
    private readonly IMetaConversionQueue _metaQueue;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<SslCommerzService> _log;

    public SslCommerzService(HttpClient http, Microsoft.Extensions.Options.IOptions<SslCommerzOptions> opt, MongoDbContext db,
        OrderLinesService lines, IMetaConversionQueue metaQueue, IServiceScopeFactory scopes, ILogger<SslCommerzService> log)
    {
        _http = http;
        _opt = opt.Value;
        _db = db;
        _lines = lines;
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

        // Every visit to the gateway gets its own transaction id: ET-000123, then ET-000123-2, and so on.
        // Orders from before attempts were recorded already used the first one.
        var number = Math.Max(order.PaymentAttempts.Count, order.TransactionId == null ? 0 : 1) + 1;
        var attempt = new PaymentAttempt
        {
            TranId = number == 1 ? order.OrderNumber! : $"{order.OrderNumber}-{number}",
            Method = order.PaymentMethod ?? "",
            Amount = Math.Round(order.TotalAmount, 2)
        };
        order.PaymentAttempts.Add(attempt);
        order.TransactionId = attempt.TranId;
        await _db.Orders.UpdateOneAsync(o => o.Id == order.Id, Builders<Order>.Update
            .Push(o => o.PaymentAttempts, attempt)
            .Set(o => o.TransactionId, attempt.TranId), cancellationToken: ct);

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
            ["tran_id"] = attempt.TranId,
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

        var currency = Str(v, "currency_type") ?? Str(v, "currency");
        var amountText = Str(v, "currency_amount") ?? Str(v, "amount");
        if (!string.Equals(currency, "BDT", StringComparison.OrdinalIgnoreCase)
            || !decimal.TryParse(amountText, NumberStyles.Number, CultureInfo.InvariantCulture, out var paid))
        {
            _log.LogWarning("SSLCommerz sent an unexpected amount on {TranId}: {Amount} {Currency}", tranId, amountText, currency);
            return null;
        }

        // The IPN and the buyer's browser report the same payment at about the same time. Each try reads the order,
        // works out the change and saves it only if nobody else changed the order meanwhile.
        for (var tries = 0; tries < 5; tries++)
        {
            var (order, saved) = await TryApplyPaymentAsync(tranId, paid, Str(v, "bank_tran_id") ?? valId,
                Str(v, "risk_level") == "1" ? Str(v, "risk_title") ?? "no reason given" : null, ct);
            if (saved) return order;
        }

        _log.LogError("Payment {TranId} is valid but could not be saved on its order", tranId);
        return null;
    }

    private async Task<(Order? Order, bool Saved)> TryApplyPaymentAsync(string tranId, decimal paid, string reference, string? risk, CancellationToken ct)
    {
        var orderNumber = OrderNumberOf(tranId);
        var order = await _db.Orders.Find(o => o.OrderNumber == orderNumber).FirstOrDefaultAsync(ct);
        if (order == null)
        {
            _log.LogWarning("SSLCommerz validated unknown tran_id {TranId}", tranId);
            return (null, true);
        }

        var attempt = order.PaymentAttempts.FirstOrDefault(a => a.TranId == tranId);
        if (attempt?.PaidAt != null || (order.PaymentStatus == PaymentStatus.Paid && order.TransactionId == tranId))
            return (order, true); // the other callback was first

        // Security check point from the docs: the amount must be what we asked the gateway to charge.
        if (paid != (attempt?.Amount ?? Math.Round(order.TotalAmount, 2)))
        {
            _log.LogWarning("SSLCommerz amount mismatch on {TranId}: {Amount} BDT", tranId, paid);
            return (null, true);
        }

        var now = DateTime.UtcNow;
        var (oldPayment, oldStatus, oldUpdated) = (order.PaymentStatus, order.Status, order.UpdatedAt);
        var alerts = new List<string>();
        if (attempt == null)
        {
            attempt = new PaymentAttempt { TranId = tranId, Method = order.PaymentMethod ?? "", Amount = paid };
            order.PaymentAttempts.Add(attempt);
        }
        attempt.PaidAt = now;
        order.UpdatedAt = now;

        var isExtraPayment = oldPayment is PaymentStatus.Paid or PaymentStatus.Refunded;
        var stockWasReturned = OrderLinesService.HasReturnedStock(order);
        var staffCancelled = oldStatus == OrderStatus.Cancelled && oldPayment == PaymentStatus.Pending;
        if (isExtraPayment)
        {
            alerts.Add($"EXTRA PAYMENT of {paid:N0} BDT received ({tranId}) on an order that was already {oldPayment}. Refund it.");
        }
        else
        {
            var needsCheck = false;
            if (staffCancelled)
            {
                needsCheck = true;
                alerts.Add("PAID AFTER STAFF CANCELLED IT. Send the order or refund the buyer.");
            }
            if (stockWasReturned)
            {
                if (!staffCancelled) alerts.Add("Payment arrived after this order was marked unpaid, so the order was reopened.");
                var unavailable = await _lines.UnavailableProductsAsync(order);
                if (unavailable.Count > 0)
                {
                    needsCheck = true;
                    alerts.Add($"CHECK STOCK before confirming: {string.Join(", ", unavailable)}.");
                }
            }

            if (string.Equals(order.PaymentMethod, "cod", StringComparison.OrdinalIgnoreCase))
            {
                order.TotalAmount -= order.CodCharge;
                order.CodCharge = 0;
                order.PaymentMethod = attempt.Method;
                alerts.Add("PAID ONLINE after the buyer switched to cash on delivery. Do not collect cash.");
            }

            if (paid != Math.Round(order.TotalAmount, 2))
            {
                needsCheck = true;
                alerts.Add($"AMOUNT DIFFERS: paid {paid:N0} BDT, order total {order.TotalAmount:N0} BDT.");
            }

            // risk_level = 1: payment is in, but the order stays Placed until an admin verifies the customer.
            if (risk != null)
            {
                needsCheck = true;
                alerts.Add($"HIGH RISK payment ({risk}). Hold and verify the customer before processing.");
            }

            order.StockReturned = false;
            order.PaymentStatus = PaymentStatus.Paid;
            order.TransactionId = tranId;
            order.GatewayReference = reference;
            order.PaidAt = now;
            order.PaymentVerifiedAt = now;
            if (order.Status is OrderStatus.Placed or OrderStatus.Cancelled)
                order.Status = needsCheck ? OrderStatus.Placed : OrderStatus.Verified;
        }

        if (alerts.Count > 0)
            order.AdminNotes = $"{order.AdminNotes}\n{string.Join("\n", alerts.Select(a => $"[Payment] {a}"))}".Trim();

        var result = await _db.Orders.ReplaceOneAsync(o => o.Id == order.Id
            && o.PaymentStatus == oldPayment && o.Status == oldStatus && o.UpdatedAt == oldUpdated, order, cancellationToken: ct);
        if (result.MatchedCount == 0) return (null, false);
        if (isExtraPayment) return (order, true);

        if (stockWasReturned) await _lines.TakeStockAsync(order);
        if (order.UserId != null)
            await _db.CartItems.DeleteManyAsync(ci => ci.UserId == order.UserId, ct);
        QueuePurchase(order);
        return (order, true);
    }

    /// <summary>Reports the sale to Meta in the background.</summary>
    public void QueuePurchase(Order order) => _metaQueue.Enqueue(async token =>
    {
        using var scope = _scopes.CreateScope();
        var meta = scope.ServiceProvider.GetRequiredService<IMetaConversionsService>();
        await meta.SendPurchaseAsync(order, token);
    });

    /// <summary>Marks a pending gateway order failed/cancelled and puts its stock back. Runs once per order.
    /// A report about an older attempt is ignored: the buyer may be paying again, or may have chosen cash.</summary>
    public async Task<Order?> MarkUnpaidAsync(string? tranId, PaymentStatus status, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(tranId)) return null;

        var orderNumber = OrderNumberOf(tranId);
        var order = await _db.Orders.FindOneAndUpdateAsync<Order>(
            o => o.OrderNumber == orderNumber && o.TransactionId == tranId
                && o.PaymentStatus == PaymentStatus.Pending && o.StockReturned != true
                // A cash on delivery order that tried paying online stays a cash order when that attempt fails.
                && o.PaymentMethod != "cod" && o.PaymentMethod != "COD",
            Builders<Order>.Update
                .Set(o => o.PaymentStatus, status)
                .Set(o => o.Status, OrderStatus.Cancelled)
                .Set(o => o.StockReturned, true)
                .Set(o => o.UpdatedAt, DateTime.UtcNow),
            new FindOneAndUpdateOptions<Order, Order> { ReturnDocument = ReturnDocument.After }, cancellationToken: ct);

        if (order != null) await _lines.ReturnStockAsync(order, ct);
        return order;
    }

    /// <summary>"ET-000123-2" is the second payment attempt of order "ET-000123".</summary>
    public static string OrderNumberOf(string tranId)
    {
        var parts = tranId.Trim().TrimStart('#').Split('-');
        return parts.Length > 2 ? $"{parts[0]}-{parts[1]}" : string.Join('-', parts);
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

    public static string? ProductName(string? snapshot)
    {
        try { return snapshot == null ? null : JsonDocument.Parse(snapshot).RootElement.GetProperty("Name").GetString(); }
        catch { return null; }
    }
}
