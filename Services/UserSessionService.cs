using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Models.DTO;
using InventoryAPI.Repositories.IRepositories;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

namespace InventoryAPI.Services;

public sealed class UserSessionService(
    AppDbContext db,
    IUserService userService,
    IConfiguration configuration,
    IPessimisticLockRepository locks) : IUserSessionService
{
    private const int AccessTokenLifetimeMinutes = 15;
    private static readonly TimeSpan StandardSessionLifetime = TimeSpan.FromHours(8);
    private static readonly TimeSpan RememberedSessionLifetime = TimeSpan.FromDays(30);
    private static readonly TimeSpan InactivityLimit = TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(10));

    public async Task<UserSessionResult> LoginAsync(
        LoginRequestDTO request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var result = await userService.LoginAsync(request);
        if (!result.Success)
        {
            object failurePayload;
            if (result.Requires2FA)
                failurePayload = new { requires2FA = true, mensaje = result.Message };
            else if (result.AccountPending)
                failurePayload = new { accountPending = true, mensaje = result.Message };
            else
                failurePayload = new { mensaje = result.Message };

            return new UserSessionResult(UserSessionStatus.Unauthorized, failurePayload);
        }

        if (result.RequirePasswordChange)
        {
            var resetToken = await userService.CreateForcedPasswordResetTokenAsync(
                result.User!.Id,
                request.CompanyId);

            return new UserSessionResult(
                UserSessionStatus.PasswordChangeRequired,
                new
                {
                    requirePasswordChange = true,
                    passwordResetToken = resetToken,
                    expiresInMinutes = 15
                });
        }

        var user = result.User!;
        var now = DateTime.UtcNow;
        var expiresAt = now.Add(request.RememberMe
            ? RememberedSessionLifetime
            : StandardSessionLifetime);
        var refreshToken = CreateOpaqueToken();
        var session = new RefreshSession
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            CompanyId = request.CompanyId,
            TokenHash = HashToken(refreshToken),
            CreatedAt = now,
            ExpiresAt = expiresAt,
            LastUsedAt = now,
            RememberMe = request.RememberMe
        };

        db.RefreshSessions.Add(session);
        await db.SaveChangesAsync(cancellationToken);

        var accessToken = CreateAccessToken(user, request.CompanyId, session.Id, now);
        var payload = new
        {
            user.Id,
            user.Username,
            user.Email,
            user.RoleId,
            companyId = request.CompanyId,
            token = accessToken
        };

        return new UserSessionResult(
            UserSessionStatus.Success,
            payload,
            refreshToken,
            expiresAt,
            request.RememberMe);
    }

    public async Task<UserSessionResult> RefreshAsync(
        string? refreshToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
            return new UserSessionResult(UserSessionStatus.Unauthorized);

        var tokenHash = HashToken(refreshToken);
        var now = DateTime.UtcNow;
        var usePostgresRowLock = string.Equals(
            db.Database.ProviderName,
            "Npgsql.EntityFrameworkCore.PostgreSQL",
            StringComparison.Ordinal);
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? transaction = null;

        try
        {
            if (usePostgresRowLock)
                transaction = await db.Database.BeginTransactionAsync(cancellationToken);

            // FOR UPDATE serializa renovaciones simultáneas del mismo refresh token.
            // Cuando la primera rota el hash y confirma, la segunda ya no encuentra
            // el hash anterior y no puede emitir otro token.
            var session = usePostgresRowLock
                ? await locks.LockRefreshSessionByHashAsync(tokenHash)
                : await db.RefreshSessions.FirstOrDefaultAsync(
                    x => x.TokenHash == tokenHash && x.RevokedAt == null && x.ExpiresAt > now,
                    cancellationToken);

            if (session is null)
                return await CompleteAsync(new UserSessionResult(
                    UserSessionStatus.Unauthorized,
                    ClearRefreshCookie: true));

            if (session.RevokedAt is not null || session.ExpiresAt <= now)
                return await CompleteAsync(new UserSessionResult(
                    UserSessionStatus.Unauthorized,
                    ClearRefreshCookie: true));

            var lastActivity = session.LastUsedAt ?? session.CreatedAt;
            if (lastActivity <= now.Subtract(InactivityLimit))
            {
                session.RevokedAt = now;
                await db.SaveChangesAsync(cancellationToken);
                return await CompleteAsync(new UserSessionResult(
                    UserSessionStatus.Unauthorized,
                    new { error = "La sesión expiró por cinco minutos de inactividad." },
                    ClearRefreshCookie: true));
            }

            var user = await db.Users.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == session.UserId, cancellationToken);
            var company = await db.Companies.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == session.CompanyId, cancellationToken);
            var valid = user is not null && company is not null &&
                user.IsActive && user.StatusId == 1 &&
                (user.RoleId == 1 || user.CompanyId == session.CompanyId) &&
                company.IsActive;

            if (valid && user!.RoleId != 1)
            {
                var license = await db.CompanyLicenses.AsNoTracking()
                    .FirstOrDefaultAsync(x => x.CompanyId == session.CompanyId, cancellationToken);
                valid = license is null || (license.IsEnabled && license.ExpiresAt > now);
            }

            if (valid)
            {
                var lastPasswordRecovery = await db.PasswordRecoveryRequests.AsNoTracking()
                    .Where(x => x.UserId == session.UserId && x.CompletedAt != null)
                    .MaxAsync(x => (DateTime?)x.CompletedAt, cancellationToken);

                if (lastPasswordRecovery.HasValue && lastPasswordRecovery.Value >= session.CreatedAt)
                    valid = false;
            }

            if (!valid)
            {
                session.RevokedAt = now;
                await db.SaveChangesAsync(cancellationToken);
                return await CompleteAsync(new UserSessionResult(
                    UserSessionStatus.Unauthorized,
                    ClearRefreshCookie: true));
            }

            var nextRefreshToken = CreateOpaqueToken();
            var nextExpiry = now.Add(session.RememberMe
                ? RememberedSessionLifetime
                : StandardSessionLifetime);

            session.TokenHash = HashToken(nextRefreshToken);
            session.LastUsedAt = now;
            session.ExpiresAt = nextExpiry;
            await db.SaveChangesAsync(cancellationToken);

            var accessToken = CreateAccessToken(user!, session.CompanyId, session.Id, now);
            var payload = new
            {
                id = user!.Id,
                username = user.Username,
                email = user.Email,
                roleId = user.RoleId,
                companyId = session.CompanyId,
                token = accessToken
            };

            return await CompleteAsync(new UserSessionResult(
                UserSessionStatus.Success,
                payload,
                nextRefreshToken,
                nextExpiry,
                session.RememberMe));
        }
        finally
        {
            if (transaction is not null)
                await transaction.DisposeAsync();
        }

        async Task<UserSessionResult> CompleteAsync(UserSessionResult result)
        {
            if (transaction is not null)
                await transaction.CommitAsync(cancellationToken);
            return result;
        }
    }

    public async Task LogoutAsync(
        string? refreshToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
            return;

        var tokenHash = HashToken(refreshToken);
        var session = await db.RefreshSessions.FirstOrDefaultAsync(
            x => x.TokenHash == tokenHash && x.RevokedAt == null,
            cancellationToken);

        if (session is null)
            return;

        session.RevokedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
    }

    private static string CreateOpaqueToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(64))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private string CreateAccessToken(User user, int companyId, Guid sessionId, DateTime now)
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(configuration["Jwt:Key"]!));
        var signing = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, user.Username ?? string.Empty),
            new Claim("UserId", user.Id.ToString()),
            new Claim("CompanyId", companyId.ToString()),
            new Claim("RoleId", user.RoleId.ToString()),
            new Claim("sid", sessionId.ToString("D")),
            new Claim(
                JwtRegisteredClaimNames.Iat,
                new DateTimeOffset(now).ToUnixTimeSeconds().ToString(),
                ClaimValueTypes.Integer64)
        };

        var token = new JwtSecurityToken(
            issuer: configuration["Jwt:Issuer"],
            audience: configuration["Jwt:Audience"],
            claims: claims,
            notBefore: now,
            expires: now.AddMinutes(AccessTokenLifetimeMinutes),
            signingCredentials: signing);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
