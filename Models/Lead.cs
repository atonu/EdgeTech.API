using MongoDB.Bson.Serialization.Attributes;

namespace EdgeTech.API.Models;

/// <summary>
/// A checkout that was started with a valid phone number but not finished. Removed when the order is placed,
/// and by MongoDB 90 days after the last change (see MongoDbInitializer).
/// </summary>
[BsonIgnoreExtraElements]
public class Lead
{
    [BsonId]
    public string Id { get; set; } = string.Empty; // random id kept in the buyer's browser
    public string Phone { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Address { get; set; } = string.Empty;
    public string District { get; set; } = string.Empty;
    public DeliveryArea? DeliveryArea { get; set; }
    public List<LeadLine> Lines { get; set; } = [];
    public decimal GoodsTotal { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public class LeadLine
{
    public string Kind { get; set; } = string.Empty; // product, package or service
    public int RefId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Quantity { get; set; }
    public decimal UnitPrice { get; set; }
}
