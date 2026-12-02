using System.ComponentModel.DataAnnotations;

namespace InventoryAPI.Services.IServices;

public sealed record PasswordRecoveryRequestDto(int CompanyId, [Required] string UsernameOrEmail);
public sealed record PasswordRecoveryCompleteDto([Required] string Token, [Required] string NewPassword);
public sealed record PasswordRecoveryBrandingRequestDto(
    [Required, StringLength(64, MinimumLength = 64)] string Token);
public sealed record PasswordRecoveryBrandingDto(
    string BusinessName,
    string? LogoUrl,
    string? PrimaryColorHex);

public interface IPasswordRecoveryService
{
    Task<ServiceResult> RequestResetAsync(PasswordRecoveryRequestDto input);
    Task<object> GetPendingAsync();
    Task<PasswordRecoveryBrandingDto?> GetBrandingAsync(string token);
    Task<ServiceResult> ApproveAsync(int id, int approverUserId);
    Task<ServiceResult> RejectAsync(int id);
    Task<ServiceResult> CompleteAsync(PasswordRecoveryCompleteDto input);
}
