using InventoryAPI.Models.DTO;

namespace InventoryAPI.Services.IServices;

public interface ISunatBillingService
{
    Task<ServiceResult> GetConfigurationAsync(int companyId);
    Task<ServiceResult> SaveConfigurationAsync(int companyId, SaveSunatConfigurationRequest request);
    Task<ServiceResult> GetDocumentsAsync(int companyId);
    Task<ServiceResult> DownloadCdrAsync(int companyId, int documentId);
}
