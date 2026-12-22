using InventoryAPI.Services.IServices;
using Microsoft.AspNetCore.Mvc;

namespace InventoryAPI.Controllers;

public sealed class WarehouseTransfersController(IWarehouseTransferService transfers) : BaseApiController
{
    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] int? inventoryId, CancellationToken ct)
    {
        if (!TryObtenerAmbito(out var companyId, out var userId)) return Unauthorized();
        return FromServiceResult(await transfers.GetAsync(companyId, userId, EsDesarrollador, inventoryId, ct));
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] WarehouseTransferCreateRequest request, CancellationToken ct)
    {
        if (!TryObtenerAmbito(out var companyId, out var userId)) return Unauthorized();
        return FromServiceResult(await transfers.CreateAsync(request, companyId, userId, EsDesarrollador, ct));
    }

    [HttpPost("{id:int}/complete")]
    public async Task<IActionResult> Complete(int id, CancellationToken ct)
    {
        if (!TryObtenerAmbito(out var companyId, out var userId)) return Unauthorized();
        return FromServiceResult(await transfers.CompleteAsync(id, companyId, userId, EsDesarrollador, ct));
    }

    [HttpPost("{id:int}/cancel")]
    public async Task<IActionResult> Cancel(int id, CancellationToken ct)
    {
        if (!TryObtenerAmbito(out var companyId, out var userId)) return Unauthorized();
        return FromServiceResult(await transfers.CancelAsync(id, companyId, userId, EsDesarrollador, ct));
    }
}
