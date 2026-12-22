using InventoryAPI.Models.Payments;

namespace InventoryAPI.Services.IServices;

public interface ICompanyPaymentAccountService
{
    Task<IReadOnlyCollection<CompanyPaymentAccountReadDto>> GetIzipayAccountsAsync(int companyId);
    Task<ServiceResult> SaveIzipayAccountAsync(int companyId, SaveIzipayPaymentAccountRequest request);
    Task<ServiceResult> DisconnectIzipayAccountAsync(int companyId, string environment);
}
