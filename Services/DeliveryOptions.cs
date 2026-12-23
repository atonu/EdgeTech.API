using EdgeTech.API.Models;

namespace EdgeTech.API.Services;

/// <summary>
/// Flat delivery charge per order, in taka. Change the amounts in the "Delivery" section of appsettings.json;
/// the website reads them from here, so they are set in one place only.
/// </summary>
public class DeliveryOptions
{
    public decimal InsideDhaka { get; set; } = 70m;
    public decimal OutsideDhaka { get; set; } = 120m;

    public decimal ChargeFor(DeliveryArea area) => area == DeliveryArea.InsideDhaka ? InsideDhaka : OutsideDhaka;
}
