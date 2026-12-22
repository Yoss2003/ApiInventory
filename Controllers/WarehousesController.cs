using InventoryAPI.Security;
using InventoryAPI.Services.IServices;
using Microsoft.AspNetCore.Mvc;
namespace InventoryAPI.Controllers;
public sealed class WarehousesController(IWarehouseService warehouses, InventoryAccessPolicy permissions) : BaseApiController
{
 [HttpGet]
 public async Task<IActionResult> Get(CancellationToken ct)
 {
  if (!TryObtenerAmbito(out var companyId, out var userId)) return Unauthorized();
  return FromServiceResult(await warehouses.GetAsync(companyId, userId, EsDesarrollador, ct));
 }
 [HttpPost]
 public async Task<IActionResult> Create([FromBody] WarehouseWriteRequest request, CancellationToken ct)
 {
  if (!TryObtenerAmbito(out var companyId, out var userId)) return Unauthorized();
  if (!await permissions.HasAsync(User, InventoryPermissionCodes.CreateInventory)) return Forbid();
  var result = await warehouses.CreateAsync(request, companyId, userId, EsDesarrollador, ct);
  return FromServiceResult(result);
 }
 [HttpPut("{id:int}")]
 public async Task<IActionResult> Update(int id, [FromBody] WarehouseWriteRequest request, CancellationToken ct)
 {
  if (!TryObtenerAmbito(out var companyId, out var userId)) return Unauthorized();
  if (!await permissions.HasAsync(User, InventoryPermissionCodes.CreateInventory)) return Forbid();
  return FromServiceResult(await warehouses.UpdateAsync(id, request, companyId, userId, EsDesarrollador, ct));
 }
}
