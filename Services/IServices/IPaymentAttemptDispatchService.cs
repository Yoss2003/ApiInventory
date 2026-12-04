using InventoryAPI.Services;

namespace InventoryAPI.Services.IServices;

/// <summary>
/// Internal boundary between local attempt creation and provider dispatch.
/// It must never be exposed as a public endpoint.
/// </summary>
public interface IPaymentAttemptDispatchService
{
    Task<ServiceResult> MarkPendingForDispatchAsync(
        int companyId,
        int attemptId,
        CancellationToken cancellationToken = default);
}
