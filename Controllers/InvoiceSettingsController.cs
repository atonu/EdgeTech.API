using System.Security.Claims;
using System.Text.Json;
using EdgeTech.API.Data;
using EdgeTech.API.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Driver;

namespace EdgeTech.API.Controllers;

[ApiController]
[Route("api/invoice-settings")]
public class InvoiceSettingsController : ControllerBase
{
    private const int MaxConfigLength = 200_000;
    private readonly MongoDbContext _db;

    public InvoiceSettingsController(MongoDbContext db) => _db = db;

    public record InvoiceSettingsDto(JsonElement Config, DateTime? UpdatedAt);
    public record UpdateInvoiceSettingsRequest(JsonElement Config);

    // Public: every invoice (customer, guest, admin) renders with this config.
    [HttpGet]
    [AllowAnonymous]
    public async Task<IActionResult> Get()
    {
        var doc = await _db.InvoiceSettings.Find(s => s.Id == InvoiceSettings.SingletonId).FirstOrDefaultAsync();
        using var parsed = JsonDocument.Parse(doc?.ConfigJson ?? "{}");
        return Ok(new InvoiceSettingsDto(parsed.RootElement.Clone(), doc?.UpdatedAt));
    }

    [HttpPut]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Update([FromBody] UpdateInvoiceSettingsRequest req)
    {
        if (req.Config.ValueKind != JsonValueKind.Object)
            return BadRequest(new { message = "Invoice config must be a JSON object." });

        var json = req.Config.GetRawText();
        if (json.Length > MaxConfigLength)
            return BadRequest(new { message = "Invoice config is too large." });

        var doc = new InvoiceSettings
        {
            ConfigJson = json,
            UpdatedAt = DateTime.UtcNow,
            UpdatedBy = User.FindFirstValue(ClaimTypes.Email) ?? User.FindFirstValue(ClaimTypes.NameIdentifier),
        };
        await _db.InvoiceSettings.ReplaceOneAsync(s => s.Id == InvoiceSettings.SingletonId, doc, new ReplaceOptions { IsUpsert = true });
        return Ok(new InvoiceSettingsDto(req.Config, doc.UpdatedAt));
    }
}
