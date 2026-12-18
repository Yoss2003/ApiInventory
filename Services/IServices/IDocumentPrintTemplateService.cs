using InventoryAPI.Models.DTO;
namespace InventoryAPI.Services.IServices;
public interface IDocumentPrintTemplateService
{
    Task<ServiceResult> GetAsync(int companyId, string documentType);
    Task<ServiceResult> SaveAsync(int companyId, string documentType, SaveDocumentPrintTemplateRequest request);
    Task<ServiceResult> GetDocumentDataAsync(int companyId, int documentId);
}