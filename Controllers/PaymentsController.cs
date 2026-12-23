using EdgeTech.API.Models;
using EdgeTech.API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EdgeTech.API.Controllers;

// SSLCommerz posts these as application/x-www-form-urlencoded. success/fail/cancel arrive via the
// customer's browser, so they redirect on to the storefront; ipn is server-to-server.
[ApiController]
[AllowAnonymous]
[Route("api/payments/sslcommerz")]
public class PaymentsController : ControllerBase
{
    private readonly SslCommerzService _ssl;

    public PaymentsController(SslCommerzService ssl) => _ssl = ssl;

    [HttpPost("success")]
    public async Task<IActionResult> Success()
    {
        var form = await Request.ReadFormAsync();
        // IPN can't reach localhost, so the success redirect validates too (idempotent with the IPN).
        var order = await _ssl.ValidateAndApplyAsync(form["val_id"]);
        var tranId = form["tran_id"].ToString();

        return order?.PaymentStatus == PaymentStatus.Paid
            ? Redirect303($"/checkout/success?orderNumber={Uri.EscapeDataString(order.OrderNumber ?? tranId)}&paid=1")
            : Redirect303($"/checkout/payment-failed?orderNumber={Uri.EscapeDataString(SslCommerzService.OrderNumberOf(tranId))}&reason=unverified");
    }

    [HttpPost("fail")]
    public Task<IActionResult> Fail() => Unpaid(PaymentStatus.Failed, "failed");

    [HttpPost("cancel")]
    public Task<IActionResult> Cancel() => Unpaid(PaymentStatus.Cancelled, "cancelled");

    [HttpPost("ipn")]
    public async Task<IActionResult> Ipn()
    {
        var form = await Request.ReadFormAsync();
        var status = form["status"].ToString().ToUpperInvariant();

        if (status == "VALID")
        {
            var order = await _ssl.ValidateAndApplyAsync(form["val_id"]);
            return order == null ? BadRequest(new { message = "Validation failed" }) : Ok(new { status = "ok" });
        }

        if ((status is "FAILED" or "CANCELLED" or "EXPIRED" or "UNATTEMPTED") && _ssl.IsSignatureValid(form))
            await _ssl.MarkUnpaidAsync(form["tran_id"], status == "FAILED" ? PaymentStatus.Failed : PaymentStatus.Cancelled);

        return Ok(new { status = "ok" });
    }

    private async Task<IActionResult> Unpaid(PaymentStatus status, string reason)
    {
        var form = await Request.ReadFormAsync();
        var tranId = form["tran_id"].ToString();
        // Unauthenticated browser post: only cancel the order (and release stock) if SSLCommerz signed it.
        var path = $"/checkout/payment-failed?orderNumber={Uri.EscapeDataString(SslCommerzService.OrderNumberOf(tranId))}&reason={reason}";
        if (_ssl.IsSignatureValid(form))
        {
            await _ssl.MarkUnpaidAsync(tranId, status);
            // Gateway's own reason, e.g. "Card Issuer Bank Declined". Shown as plain text, capped in length.
            var error = form["error"].ToString().Trim();
            if (error.Length > 0)
                path += "&message=" + Uri.EscapeDataString(error.Length > 150 ? error[..150] : error);
        }

        return Redirect303(path);
    }

    private IActionResult Redirect303(string path)
    {
        Response.Headers.Location = _ssl.FrontendUrl + path;
        return StatusCode(StatusCodes.Status303SeeOther);
    }
}
