using InventoryAPI.Services;
namespace InventoryAPI.Services.IServices;
public sealed record WarehouseWriteRequest(int InventoryId, string Code, string Name, string? Address, bool IsDefault, bool IsActive = true);
public interface IWarehouseService
{
 Task<ServiceResult> GetAsync(int companyId, int userId, bool isDeveloper, CancellationToken ct = default);
 Task<ServiceResult> CreateAsync(WarehouseWriteRequest request, int companyId, int userId, bool isDeveloper, CancellationToken ct = default);
 Task<ServiceResult> UpdateAsync(int warehouseId, WarehouseWriteRequest request, int companyId, int userId, bool isDeveloper, CancellationToken ct = default);
}
