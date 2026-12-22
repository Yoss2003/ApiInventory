namespace InventoryAPI.Services.IServices;

public interface IDocumentDesignRecognitionService
{
    Task<ServiceResult> AnalyzeAsync(int companyId, string documentType, string contentType, byte[] imageBytes, CancellationToken cancellationToken);
}