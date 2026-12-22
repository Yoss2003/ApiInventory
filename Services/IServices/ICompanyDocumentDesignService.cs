using InventoryAPI.Models.DTO;

namespace InventoryAPI.Services.IServices;

public interface ICompanyDocumentDesignService
{
    Task<ServiceResult> GetAllAsync(int companyId);
    Task<ServiceResult> SaveAsync(int companyId, int designId, SaveCompanyDocumentDesignRequest request);
    Task<ServiceResult> DeleteAsync(int companyId, int designId);
    Task<ServiceResult> SetActiveAsync(int companyId, int designId, string documentType);
}