using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Models.Payments;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;
namespace InventoryAPI.Services;
public sealed class WarehouseService(AppDbContext db, IInventoryScopeService inventoryScope) : IWarehouseService
{
 public async Task<ServiceResult> GetAsync(int companyId, int userId, bool isDeveloper, CancellationToken ct = default)
 {
  if (companyId <= 0 || userId <= 0) return ServiceResult.BadRequest("El ámbito de empresa y usuario no es válido.");
  var accessible = inventoryScope.GetAccessibleInventoryIds(companyId, userId, isDeveloper, excludeMaster: true);
  var rows = await db.Warehouses.AsNoTracking().Where(x => x.CompanyId == companyId && accessible.Contains(x.InventoryId))
   .OrderBy(x => x.InventoryId).ThenByDescending(x => x.IsDefault).ThenBy(x => x.Name)
   .Select(x => new { x.Id, x.CompanyId, x.InventoryId, x.Code, x.Name, x.Address, x.IsDefault, x.IsActive, x.CreatedAtUtc, x.UpdatedAtUtc })
   .ToListAsync(ct);
  return ServiceResult.Ok(rows);
 }
 public async Task<ServiceResult> CreateAsync(WarehouseWriteRequest request, int companyId, int userId, bool isDeveloper, CancellationToken ct = default)
 {
  var validation = Validate(request); if (validation is not null) return ServiceResult.BadRequest(validation);
  var writable = inventoryScope.GetAccessibleInventoryIds(companyId, userId, isDeveloper, requireWrite: true, excludeMaster: true);
  if (!await writable.ContainsAsync(request.InventoryId, ct)) return ServiceResult.Forbid();
  var code = request.Code.Trim().ToUpperInvariant();
  if (await db.Warehouses.AnyAsync(x => x.CompanyId == companyId && x.InventoryId == request.InventoryId && x.Code == code, ct))
   return ServiceResult.Conflict("Ya existe un almacén con ese código en el inventario.");
  if (request.IsDefault)
  {
   var defaults = await db.Warehouses.Where(x => x.CompanyId == companyId && x.InventoryId == request.InventoryId && x.IsDefault).ToListAsync(ct);
   foreach (var item in defaults) item.IsDefault = false;
  }
  var now = DateTime.UtcNow;
  var warehouse = new Warehouse { CompanyId = companyId, InventoryId = request.InventoryId, Code = code, Name = request.Name.Trim(), Address = Normalize(request.Address), IsDefault = request.IsDefault, IsActive = request.IsActive, CreatedAtUtc = now, UpdatedAtUtc = now };
  db.Warehouses.Add(warehouse);
  await db.SaveChangesAsync(ct);
  return ServiceResult.Created(new { warehouse.Id, warehouse.CompanyId, warehouse.InventoryId, warehouse.Code, warehouse.Name, warehouse.Address, warehouse.IsDefault, warehouse.IsActive, warehouse.CreatedAtUtc });
 }
 public async Task<ServiceResult> UpdateAsync(int warehouseId, WarehouseWriteRequest request, int companyId, int userId, bool isDeveloper, CancellationToken ct = default)
 {
  if (warehouseId <= 0) return ServiceResult.BadRequest("El almacén no es válido.");
  var validation = Validate(request); if (validation is not null) return ServiceResult.BadRequest(validation);
  var writable = inventoryScope.GetAccessibleInventoryIds(companyId, userId, isDeveloper, requireWrite: true, excludeMaster: true);
  if (!await writable.ContainsAsync(request.InventoryId, ct)) return ServiceResult.Forbid();
  var warehouse = await db.Warehouses.FirstOrDefaultAsync(x => x.Id == warehouseId && x.CompanyId == companyId && x.InventoryId == request.InventoryId, ct);
  if (warehouse is null) return ServiceResult.NotFound("Almacén no encontrado.");
  if (!request.IsActive && warehouse.IsDefault) return ServiceResult.Conflict("No se puede desactivar el almacén predeterminado.");
  if (!request.IsActive)
  {
   var hasStock = await db.WarehouseStocks.AnyAsync(x => x.WarehouseId == warehouseId && x.Quantity > 0, ct);
   var hasLots = await db.InventoryLots.AnyAsync(x => x.WarehouseId == warehouseId && x.AvailableQuantity > 0, ct);
   var hasOpenTransfers = await db.WarehouseTransfers.AnyAsync(x => (x.SourceWarehouseId == warehouseId || x.DestinationWarehouseId == warehouseId) && x.Status != "Completed" && x.Status != "Cancelled", ct);
   var hasActiveReservations = await db.InventoryReservations.AnyAsync(x => x.CompanyId == companyId && x.WarehouseId == warehouseId && x.Status == InventoryReservationStatus.Active, ct);
   if (hasStock || hasLots || hasOpenTransfers || hasActiveReservations)
    return ServiceResult.Conflict("No se puede desactivar un almacén con existencias, reservas de pago o transferencias pendientes.");
  }
  var code = request.Code.Trim().ToUpperInvariant();
  if (await db.Warehouses.AnyAsync(x => x.CompanyId == companyId && x.InventoryId == warehouse.InventoryId && x.Id != warehouseId && x.Code == code, ct))
   return ServiceResult.Conflict("Ya existe otro almacén con ese código en el inventario.");
  if (request.IsDefault)
  {
   var defaults = await db.Warehouses.Where(x => x.CompanyId == companyId && x.InventoryId == warehouse.InventoryId && x.Id != warehouseId && x.IsDefault).ToListAsync(ct);
   foreach (var item in defaults) item.IsDefault = false;
  }
  warehouse.Code = code; warehouse.Name = request.Name.Trim(); warehouse.Address = Normalize(request.Address);
  warehouse.IsDefault = request.IsDefault; warehouse.IsActive = request.IsActive; warehouse.UpdatedAtUtc = DateTime.UtcNow;
  await db.SaveChangesAsync(ct);
  return ServiceResult.Ok(new { warehouse.Id, warehouse.CompanyId, warehouse.InventoryId, warehouse.Code, warehouse.Name, warehouse.Address, warehouse.IsDefault, warehouse.IsActive, warehouse.UpdatedAtUtc });
 }
 private static string? Validate(WarehouseWriteRequest request)
 {
  if (request.InventoryId <= 0) return "Selecciona un inventario válido.";
  if (string.IsNullOrWhiteSpace(request.Code) || request.Code.Trim().Length > 32) return "El código es obligatorio y admite hasta 32 caracteres.";
  if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Trim().Length > 120) return "El nombre es obligatorio y admite hasta 120 caracteres.";
  if (request.Address?.Length > 500) return "La dirección admite hasta 500 caracteres.";
  return null;
 }
 private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
