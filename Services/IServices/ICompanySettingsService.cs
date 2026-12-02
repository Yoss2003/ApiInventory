using InventoryAPI.Models.DTO;

namespace InventoryAPI.Services.IServices;

public interface ICompanySettingsService
{
    Task<CompanySettingsReadDto?> GetAsync(int companyId);
    Task<CompanyRegionalSettingsDto?> GetRegionalAsync(int companyId);
    Task<ServiceResult> SaveAsync(int companyId, CompanySettingsWriteDto request);
    Task<CompanySmtpCredentials?> GetSmtpCredentialsAsync(int companyId);
    Task<CompanyLateFeeSettings> GetLateFeeSettingsAsync(int companyId);
}
