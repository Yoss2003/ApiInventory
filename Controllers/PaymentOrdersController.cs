using InventoryAPI.Models.Payments;
using InventoryAPI.Services.IServices;
using Microsoft.AspNetCore.Mvc;

namespace InventoryAPI.Controllers;

public sealed class PaymentOrdersController(ISaleService saleService) : BaseApiController
{
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateQrPaymentOrderRequest request)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        if (!TryObtenerAmbito(out var companyId, out var userId)) return Unauthorized();

        return FromServiceResult(await saleService.CreateQrPaymentOrderAsync(
            request, companyId, userId, EsDesarrollador));
    }

    [HttpGet("{publicId:guid}")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Get(Guid publicId)
    {
        if (!TryObtenerAmbito(out var companyId, out var userId)) return Unauthorized();

        return FromServiceResult(await saleService.GetPaymentOrderAsync(
            publicId, companyId, userId, EsDesarrollador));
    }

    [HttpPost("{publicId:guid}/cancel")]
    public async Task<IActionResult> Cancel(Guid publicId)
    {
        if (!TryObtenerAmbito(out var companyId, out var userId)) return Unauthorized();

        return FromServiceResult(await saleService.CancelPaymentOrderAsync(
            publicId, companyId, userId, EsDesarrollador));
    }
}
