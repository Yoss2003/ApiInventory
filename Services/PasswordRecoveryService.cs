using System.Security.Cryptography;
using System.Text;
using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Repositories.IRepositories;
using InventoryAPI.Security;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Services;

public sealed class PasswordRecoveryService(
    AppDbContext db,
    IPessimisticLockRepository locks,
    IConfiguration config,
    IEmailSender emailSender,
    ILogger<PasswordRecoveryService> logger) : IPasswordRecoveryService
{
    private static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private Task SendEmailAsync(string to, string subject, string body) =>
        emailSender.SendAsync(new OutboundEmail(to, subject, body));

    public async Task<ServiceResult> RequestResetAsync(PasswordRecoveryRequestDto input)
    {
        if (input.CompanyId <= 0 || string.IsNullOrWhiteSpace(input.UsernameOrEmail))
            return ServiceResult.BadRequest("Selecciona una empresa e ingresa tu usuario o correo.");

        var name = input.UsernameOrEmail.Trim();
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u =>
            u.CompanyId == input.CompanyId &&
            (u.Username == name || u.Email == name));

        if (user is null)
            return ServiceResult.BadRequest("El usuario o correo no pertenece a la empresa seleccionada.");

        if (!user.IsActive || user.StatusId != 1)
            return ServiceResult.BadRequest("La cuenta no se encuentra activa.");

        if (string.IsNullOrWhiteSpace(user.Email))
            return ServiceResult.BadRequest("La cuenta no tiene un correo registrado para recuperación.");

        var now = DateTime.UtcNow;

        var hasPendingRequest = await db.PasswordRecoveryRequests.AsNoTracking().AnyAsync(r =>
            r.UserId == user.Id &&
            r.CompanyId == input.CompanyId &&
            !r.Rejected &&
            r.ApprovedAt == null &&
            r.CompletedAt == null);

        if (hasPendingRequest)
            return ServiceResult.Conflict("Ya tienes una solicitud de recuperación pendiente de revisión.");

        var hasActiveApprovedRequest = await db.PasswordRecoveryRequests.AsNoTracking().AnyAsync(r =>
            r.UserId == user.Id &&
            r.CompanyId == input.CompanyId &&
            !r.Rejected &&
            r.ApprovedAt != null &&
            r.CompletedAt == null &&
            r.ExpiresAt > now);

        if (hasActiveApprovedRequest)
            return ServiceResult.Conflict("Tu solicitud ya fue aprobada. Revisa tu correo para usar el enlace vigente.");

        var request = new PasswordRecoveryRequest { CompanyId = input.CompanyId, UserId = user.Id };
        db.PasswordRecoveryRequests.Add(request);
        await db.SaveChangesAsync();

        var developerMail = config["PasswordRecovery:DeveloperEmail"];
        if (!string.IsNullOrWhiteSpace(developerMail))
        {
            try
            {
                await SendEmailAsync(developerMail, "OmniStock: solicitud de recuperación",
                    $"Solicitud #{request.Id} pendiente de revisión. Ingresa a Gestión Dev para aprobarla. No responda con contraseñas.");
            }
            catch { }
        }

        return ServiceResult.Ok(new { message = "Solicitud enviada. El desarrollador revisará tu petición." });
    }

    public async Task<object> GetPendingAsync()
    {
        return await db.PasswordRecoveryRequests.AsNoTracking()
            .Where(r => !r.Rejected && r.ApprovedAt == null && r.CompletedAt == null)
            .OrderByDescending(r => r.RequestedAt)
            .Select(r => new
            {
                r.Id,
                r.CompanyId,
                r.UserId,
                r.RequestedAt,
                username = db.Users.Where(u => u.Id == r.UserId).Select(u => u.Username).FirstOrDefault(),
                company = db.Companies.Where(c => c.Id == r.CompanyId).Select(c => c.BusinessName).FirstOrDefault()
            }).ToListAsync();
    }

    public async Task<ServiceResult> ApproveAsync(int id, int approverUserId)
    {
        var request = await db.PasswordRecoveryRequests.FirstOrDefaultAsync(r => r.Id == id);
        if (request is null || request.Rejected || request.ApprovedAt != null || request.CompletedAt != null)
            return ServiceResult.Conflict("Solicitud inexistente o ya procesada.");

        var target = await db.Users.AsNoTracking().FirstOrDefaultAsync(u =>
            u.Id == request.UserId && u.CompanyId == request.CompanyId);
        if (target is null || !target.IsActive || string.IsNullOrWhiteSpace(target.Email))
            return ServiceResult.Conflict("El usuario no está activo o no tiene correo registrado.");

        var frontend = config["PasswordRecovery:FrontendBaseUrl"]?.TrimEnd('/');
        if (string.IsNullOrWhiteSpace(frontend) ||
            !Uri.TryCreate(frontend, UriKind.Absolute, out var url) ||
            (url.Scheme != Uri.UriSchemeHttps && url.Host != "localhost"))
            return ServiceResult.ServiceUnavailable("Configura FrontendBaseUrl con HTTPS.");

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var link = frontend + "/reset-password?token=" + Uri.EscapeDataString(token);
        request.ApprovedAt = DateTime.UtcNow;
        request.ApprovedByUserId = approverUserId;
        request.ExpiresAt = DateTime.UtcNow.AddMinutes(30);
        request.TokenHash = HashToken(token);
        await db.SaveChangesAsync();

        try
        {
            await SendEmailAsync(target.Email, "Recuperación aprobada - OmniStock",
                $"Se aprobó tu solicitud. En los próximos 30 minutos, establece tu propia contraseña mediante este enlace de un solo uso:\n{link}\nSi no lo solicitaste, comunícate con el administrador.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "No se pudo enviar el enlace de recuperación para la solicitud {RequestId}.",
                request.Id);
            request.ApprovedAt = null;
            request.ApprovedByUserId = null;
            request.ExpiresAt = null;
            request.TokenHash = null;
            await db.SaveChangesAsync();
            return ServiceResult.ServiceUnavailable(
                "No fue posible enviar el correo mediante el servicio global. Vuelve a intentar cuando se restablezca el servicio.");
        }

        return ServiceResult.Ok(new { message = "Aprobado. Se envió un enlace temporal al correo registrado." });
    }

    public async Task<ServiceResult> RejectAsync(int id)
    {
        var request = await db.PasswordRecoveryRequests.FirstOrDefaultAsync(x => x.Id == id && x.ApprovedAt == null);
        if (request is null) return ServiceResult.NotFound();
        request.Rejected = true;
        await db.SaveChangesAsync();
        return ServiceResult.NoContent();
    }

    public async Task<ServiceResult> CompleteAsync(PasswordRecoveryCompleteDto input)
    {
        if (string.IsNullOrWhiteSpace(input.Token) || input.Token.Length != 64 ||
            string.IsNullOrWhiteSpace(input.NewPassword) || input.NewPassword.Length < 12 || input.NewPassword.Length > 128)
            return ServiceResult.BadRequest("Enlace inválido o contraseña fuera de 12–128 caracteres.");

        var hash = HashToken(input.Token);
        await using var transaction = await db.Database.BeginTransactionAsync();
        var request = await locks.LockPasswordRecoveryByHashAsync(hash);
        if (request is null || request.ApprovedAt is null || request.CompletedAt != null || request.ExpiresAt <= DateTime.UtcNow)
            return ServiceResult.BadRequest("Enlace inválido, utilizado o expirado.");

        var user = await locks.LockUserAsync(request.UserId);
        if (user is null || !user.IsActive || user.CompanyId != request.CompanyId)
            return ServiceResult.BadRequest("Cuenta no disponible.");

        user.Password = PasswordHashService.HashPassword(input.NewPassword);
        user.MustChangePassword = false;
        request.CompletedAt = DateTime.UtcNow;
        request.TokenHash = null;

        var others = await db.PasswordRecoveryRequests
            .Where(x => x.UserId == request.UserId && x.Id != request.Id && x.CompletedAt == null)
            .ToListAsync();
        foreach (var other in others)
        {
            other.TokenHash = null;
            other.Rejected = true;
        }

        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return ServiceResult.Ok(new { message = "Contraseña actualizada. Ya puedes iniciar sesión." });
    }
}
