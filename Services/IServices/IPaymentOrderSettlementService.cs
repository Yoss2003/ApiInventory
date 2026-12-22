using InventoryAPI.Models.Payments;

namespace InventoryAPI.Services.IServices;

/// <summary>
/// Converts an authenticated provider approval into a sale and consumes its stock reservation
/// atomically. This is an internal application service; it must not be exposed as a browser endpoint.
/// </summary>
public interface IPaymentOrderSettlementService
{
    Task<ServiceResult> SettleVerifiedApprovalAsync(
        int companyId,
        VerifiedPaymentApproval approval,
        CancellationToken cancellationToken = default);
}
