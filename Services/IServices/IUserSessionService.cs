using InventoryAPI.Models.DTO;

namespace InventoryAPI.Services.IServices;

public enum UserSessionStatus
{
    Success,
    Unauthorized,
    PasswordChangeRequired
}

public sealed record UserSessionResult(
    UserSessionStatus Status,
    object? Payload = null,
    string? RefreshToken = null,
    DateTime? RefreshExpiresAt = null,
    bool RememberMe = false,
    bool ClearRefreshCookie = false);

public interface IUserSessionService
{
    Task<UserSessionResult> LoginAsync(LoginRequestDTO request, CancellationToken cancellationToken = default);

    Task<UserSessionResult> RefreshAsync(string? refreshToken, CancellationToken cancellationToken = default);

    Task LogoutAsync(string? refreshToken, CancellationToken cancellationToken = default);
}
