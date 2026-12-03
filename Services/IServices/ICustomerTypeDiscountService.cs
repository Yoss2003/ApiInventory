using InventoryAPI.Models.DTO;

namespace InventoryAPI.Services.IServices;

public interface ICustomerTypeDiscountService
{
    Task<List<CustomerTypeDiscountReadDto>> GetAsync(int companyId);
    Task<ServiceResult> SaveAsync(int companyId, IReadOnlyCollection<CustomerTypeDiscountWriteDto> rules);
}
