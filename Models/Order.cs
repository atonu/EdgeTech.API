using System.Text.Json;
using MongoDB.Bson.Serialization.Attributes;

namespace EdgeTech.API.Models;

[BsonIgnoreExtraElements]
public class Order
{
    public int Id { get; set; }
    public string? OrderNumber { get; set; }
    public string? UserId { get; set; }
    public OrderStatus Status { get; set; } = OrderStatus.Placed;
    public string CustomerName { get; set; } = string.Empty;
    public string CustomerEmail { get; set; } = string.Empty;
    public string CustomerPhone { get; set; } = string.Empty;
    public bool IsGuestOrder { get; set; }
    public decimal TotalAmount { get; set; } // includes CodCharge and DeliveryCharge
    public decimal CodCharge { get; set; } // 1% of the goods total, cash on delivery only
    public DeliveryArea? DeliveryArea { get; set; } // null: older order, or services only
    public decimal DeliveryCharge { get; set; }
    public string ShippingAddress { get; set; } = string.Empty; // JSON
    public string? Notes { get; set; }
    public string? AdminNotes { get; set; }
    public string? PaymentMethod { get; set; }
    public string? TransactionId { get; set; }
    // True once a cancelled or unpaid order has put its products back, so the count changes only once.
    public bool StockReturned { get; set; }
    public PaymentStatus PaymentStatus { get; set; } = PaymentStatus.Pending;
    public string? GatewayReference { get; set; }
    // One entry per visit to the payment gateway. TransactionId holds the current one.
    public List<PaymentAttempt> PaymentAttempts { get; set; } = [];
    public DateTime? PaidAt { get; set; }
    public DateTime? PaymentVerifiedAt { get; set; }
    public string? Fbp { get; set; }
    public string? Fbc { get; set; }
    public string? GaClientId { get; set; }
    public string? Gclid { get; set; }
    public string? ClientIp { get; set; }
    public string? UserAgent { get; set; }
    public bool CapiSent { get; set; }
    public DateTime? CapiSentAt { get; set; }
    public bool IsEmi { get; set; }
    public int? EmiTenureMonths { get; set; }
    public int EmiCompletedMonths { get; set; }
    public decimal? EmiMonthlyAmount { get; set; }
    public string? EmiBank { get; set; }
    // Secret handed back when the order is placed so the buyer (guest or not) can open the invoice.
    public string? InvoiceToken { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    // Navigation
    public ApplicationUser? User { get; set; }
    public ICollection<OrderItem> Items { get; set; } = [];
    public List<OrderService> Services { get; set; } = [];

    // Bundle lines. Component products are decremented from stock like standalone items, but they
    // are billed as a single unit at PackagePrice — recorded here so admins see the applied discount.
    public List<OrderPackage> Packages { get; set; } = [];
}

public class PaymentAttempt
{
    public string TranId { get; set; } = string.Empty;
    public string Method { get; set; } = string.Empty;
    public decimal Amount { get; set; } // what the gateway was asked to charge
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? PaidAt { get; set; }
}

public class OrderService
{
    public int ServiceId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? ImageUrl { get; set; }
    public decimal UnitPrice { get; set; }
    public int Quantity { get; set; } = 1;
    public bool IsPerUnit { get; set; }
}

// A package line captured on an order at the price it was sold for.
public class OrderPackage
{
    public int PackageId { get; set; }
    public string Name { get; set; } = string.Empty;
    public decimal RegularPrice { get; set; }
    public decimal PackagePrice { get; set; }
    public int Quantity { get; set; } = 1;
    public List<OrderPackageItem> Items { get; set; } = [];
}

public class OrderPackageItem
{
    public int ProductId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public int Quantity { get; set; }
    public decimal UnitPrice { get; set; }
}

public enum OrderStatus
{
    Placed,
    Verified,
    InProgress,
    Done,
    Cancelled
}

public enum DeliveryArea
{
    InsideDhaka,
    OutsideDhaka
}

public enum PaymentStatus
{
    Pending,
    Paid,
    Failed,
    Cancelled,
    Refunded
}
