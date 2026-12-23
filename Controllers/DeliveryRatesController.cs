using EdgeTech.API.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace EdgeTech.API.Controllers;

[ApiController]
[Route("api/delivery-rates")]
public class DeliveryRatesController(IOptions<DeliveryOptions> delivery) : ControllerBase
{
    [HttpGet]
    public IActionResult Get() => Ok(new { delivery.Value.InsideDhaka, delivery.Value.OutsideDhaka });
}
