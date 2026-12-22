using MongoDB.Bson.Serialization.Attributes;

namespace EdgeTech.API.Models;

// Single document holding the admin-editable invoice config (a JSON object, see the web app's invoice defaults).
[BsonIgnoreExtraElements]
public class InvoiceSettings
{
    public const string SingletonId = "default";

    [BsonId]
    public string Id { get; set; } = SingletonId;
    public string ConfigJson { get; set; } = "{}";
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public string? UpdatedBy { get; set; }
}
