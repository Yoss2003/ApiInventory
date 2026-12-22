using InventoryAPI.Models.DTO;

namespace InventoryAPI.Services.IServices;

public interface ICustomerBenefitService
{
    Task<List<CustomerBenefitReadDto>> GetByCustomerAsync(int customerId, int companyId, bool includeInactive = false);
    Task<ServiceResult> CreateAsync(int customerId, CustomerBenefitWriteDto dto, int companyId);
    Task<ServiceResult> UpdateAsync(int customerId, int benefitId, CustomerBenefitWriteDto dto, int companyId);
    Task<ServiceResult> DeleteAsync(int customerId, int benefitId, int companyId);
    Task<ServiceResult> GetPurchaseHistoryAsync(int customerId, int companyId);
}
