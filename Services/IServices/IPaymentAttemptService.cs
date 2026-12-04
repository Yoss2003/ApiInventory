using InventoryAPI.Models.Payments;

namespace InventoryAPI.Services.IServices;

public interface IPaymentAttemptService
{
    Task<ServiceResult> CreateAsync(
        Guid paymentOrderPublicId,
        int companyId,
        int userId,
        bool isDeveloper,
        CreatePaymentAttemptRequest request);

    Task<ServiceResult> GetAsync(
        Guid paymentOrderPublicId,
        int attemptId,
        int companyId,
        int userId,
        bool isDeveloper);
}
