using System.Text.RegularExpressions;
using EdgeTech.API.Data;
using EdgeTech.API.Models;
using EdgeTech.API.Models.DTOs;
using EdgeTech.API.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MongoDB.Driver;

namespace EdgeTech.API.Controllers;

[ApiController]
[Route("api/leads")]
public partial class LeadsController(MongoDbContext db, OrderLinesService orderLines) : ControllerBase
{
    /// <summary>Saves an unfinished checkout, or updates the one this browser saved before.</summary>
    [HttpPut("{id:guid}")]
    [EnableRateLimiting("leads")]
    public async Task<IActionResult> Save(Guid id, [FromBody] SaveLeadRequest req)
    {
        var phone = BdMobile().Match(Regex.Replace(req.Phone ?? "", @"[\s-]", ""));
        var items = req.Items ?? [];
        var packages = req.Packages ?? [];
        var services = req.Services ?? [];
        if (!phone.Success || items.Count + packages.Count + services.Count is 0 or > 100)
            return BadRequest(new { message = "A valid mobile number and a cart are needed." });

        // Names and prices come from the shop's own data, never from the browser.
        var lines = await orderLines.BuildAsync(
            items.Select(i => new LineRequest(i.ProductId, i.Quantity)),
            packages.Select(p => new LineRequest(p.PackageId, p.Quantity)),
            services.Select(s => new LineRequest(s.ServiceId, s.Quantity)));

        var leadLines = lines.Items.Select(i => new LeadLine { Kind = "product", RefId = i.ProductId, Name = SslCommerzService.ProductName(i.ProductSnapshot) ?? "", Quantity = i.Quantity, UnitPrice = i.UnitPrice })
            .Concat(lines.Packages.Select(p => new LeadLine { Kind = "package", RefId = p.PackageId, Name = p.Name, Quantity = p.Quantity, UnitPrice = p.PackagePrice }))
            .Concat(lines.Services.Select(s => new LeadLine { Kind = "service", RefId = s.ServiceId, Name = s.Name, Quantity = s.Quantity, UnitPrice = s.UnitPrice }))
            .ToList();

        var now = DateTime.UtcNow;
        var leadId = id.ToString("N");
        await db.Leads.UpdateOneAsync(l => l.Id == leadId, Builders<Lead>.Update
            .Set(l => l.Phone, "0" + phone.Groups[1].Value)
            .Set(l => l.Name, Cut(req.Name, 100))
            .Set(l => l.Address, Cut(req.Address, 300))
            .Set(l => l.District, Cut(req.District, 60))
            .Set(l => l.DeliveryArea, req.DeliveryArea)
            .Set(l => l.Lines, leadLines)
            .Set(l => l.GoodsTotal, lines.GoodsTotal)
            .Set(l => l.UpdatedAt, now)
            .SetOnInsert(l => l.CreatedAt, now), new UpdateOptions { IsUpsert = true });
        return NoContent();
    }

    /// <summary>The buyer pressed "Not you? Clear".</summary>
    [HttpDelete("{id:guid}")]
    [EnableRateLimiting("leads")]
    public async Task<IActionResult> Delete(Guid id)
    {
        var leadId = id.ToString("N");
        await db.Leads.DeleteOneAsync(l => l.Id == leadId);
        return NoContent();
    }

    private static string Cut(string? value, int max)
    {
        var text = value?.Trim() ?? "";
        return text.Length <= max ? text : text[..max];
    }

    [GeneratedRegex(@"^(?:\+?88)?0?(1[3-9]\d{8})$")]
    private static partial Regex BdMobile();
}
