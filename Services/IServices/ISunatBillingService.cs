using InventoryAPI.Models.DTO;

namespace InventoryAPI.Services.IServices;

public interface ISunatBillingService
{
    Task<ServiceResult> GetConfigurationAsync(int companyId);
    Task<ServiceResult> SaveConfigurationAsync(int companyId, SaveSunatConfigurationRequest request);
    Task<ServiceResult> GetDocumentsAsync(int companyId, string? documentType, string? status, DateTime? createdFromUtc, DateTime? createdToUtc, DateTime? submittedFromUtc, DateTime? submittedToUtc);
    Task<ServiceResult> DownloadCdrAsync(int companyId, int documentId);
    Task<ServiceResult> DownloadXmlAsync(int companyId, int documentId);
}
