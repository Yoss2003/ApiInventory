using InventoryAPI.Services;

namespace InventoryAPI.Services.IServices;

public sealed record WarehouseTransferLineRequest(int ArticleId, decimal Quantity, int? InventoryLotId = null);
public sealed record WarehouseTransferCreateRequest(int InventoryId, int SourceWarehouseId, int DestinationWarehouseId, Guid IdempotencyKey, string? Notes, IReadOnlyList<WarehouseTransferLineRequest> Lines);

public interface IWarehouseTransferService
{
    Task<ServiceResult> GetAsync(int companyId, int userId, bool isDeveloper, int? inventoryId, CancellationToken ct = default);
    Task<ServiceResult> CreateAsync(WarehouseTransferCreateRequest request, int companyId, int userId, bool isDeveloper, CancellationToken ct = default);
    Task<ServiceResult> CompleteAsync(int transferId, int companyId, int userId, bool isDeveloper, CancellationToken ct = default);
    Task<ServiceResult> CancelAsync(int transferId, int companyId, int userId, bool isDeveloper, CancellationToken ct = default);
}
