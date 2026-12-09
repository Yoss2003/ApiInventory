using System.Net;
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

    private Task SendEmailAsync(string to, string subject, string body, bool isHtml = false) =>
        emailSender.SendAsync(new OutboundEmail(to, subject, body, IsHtml: isHtml));

    private static ServiceResult GenericRequestResponse() =>
        ServiceResult.Ok(new
        {
            message = "Si los datos corresponden a una cuenta activa con correo registrado, recibirás una notificación cuando tu solicitud pueda continuar."
        });

    public async Task<ServiceResult> RequestResetAsync(PasswordRecoveryRequestDto input)
    {
        if (input.CompanyId <= 0 || string.IsNullOrWhiteSpace(input.UsernameOrEmail))
            return ServiceResult.BadRequest("Selecciona una empresa e ingresa tu usuario o correo.");

        var name = input.UsernameOrEmail.Trim();
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u =>
            u.CompanyId == input.CompanyId &&
            (u.Username == name || u.Email == name));

        // Todas las respuestas relacionadas con la elegibilidad de una cuenta son públicas e indistinguibles.
        if (user is null || !user.IsActive || user.StatusId != 1 || string.IsNullOrWhiteSpace(user.Email))
            return GenericRequestResponse();

        // PostgreSQL serializa las solicitudes de recuperación por usuario dentro de esta transacción.
        // La segunda petición concurrente vuelve a consultar el estado después de adquirir el bloqueo.
        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync()
            : null;

        if (transaction is not null)
            await locks.AcquirePasswordRecoveryUserLockAsync(user.Id);

        var currentUser = await db.Users.AsNoTracking().FirstOrDefaultAsync(u =>
            u.Id == user.Id && u.CompanyId == input.CompanyId);

        if (currentUser is null || !currentUser.IsActive || currentUser.StatusId != 1 ||
            string.IsNullOrWhiteSpace(currentUser.Email))
            return GenericRequestResponse();

        var now = DateTime.UtcNow;
        var hasPendingRequest = await db.PasswordRecoveryRequests.AsNoTracking().AnyAsync(r =>
            r.UserId == currentUser.Id &&
            r.CompanyId == input.CompanyId &&
            !r.Rejected &&
            r.ApprovedAt == null &&
            r.CompletedAt == null);

        if (hasPendingRequest)
            return GenericRequestResponse();

        var hasActiveApprovedRequest = await db.PasswordRecoveryRequests.AsNoTracking().AnyAsync(r =>
            r.UserId == currentUser.Id &&
            r.CompanyId == input.CompanyId &&
            !r.Rejected &&
            r.ApprovedAt != null &&
            r.CompletedAt == null &&
            r.ExpiresAt > now);

        if (hasActiveApprovedRequest)
            return GenericRequestResponse();

        // Los enlaces aprobados pero expirados dejan de bloquear una nueva solicitud.
        var expiredRequests = await db.PasswordRecoveryRequests
            .Where(r => r.UserId == currentUser.Id &&
                r.CompanyId == input.CompanyId &&
                !r.Rejected &&
                r.ApprovedAt != null &&
                r.CompletedAt == null &&
                (r.ExpiresAt == null || r.ExpiresAt <= now))
            .ToListAsync();

        foreach (var expiredRequest in expiredRequests)
        {
            expiredRequest.Rejected = true;
            expiredRequest.TokenHash = null;
        }

        var request = new PasswordRecoveryRequest { CompanyId = input.CompanyId, UserId = currentUser.Id };
        db.PasswordRecoveryRequests.Add(request);
        await db.SaveChangesAsync();

        if (transaction is not null)
            await transaction.CommitAsync();

        var developerMail = config["PasswordRecovery:DeveloperEmail"];
        if (!string.IsNullOrWhiteSpace(developerMail))
        {
            try
            {
                await SendEmailAsync(developerMail, "OmniStock: solicitud de recuperación",
                    $"Solicitud #{request.Id} pendiente de revisión. Ingresa a Gestión Dev para aprobarla. No responda con contraseñas.");
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "No se pudo notificar al desarrollador sobre la solicitud de recuperación {RequestId}.",
                    request.Id);
            }
        }

        return GenericRequestResponse();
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

    public async Task<PasswordRecoveryBrandingDto?> GetBrandingAsync(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length != 64) return null;

        var tokenHash = HashToken(token);
        var now = DateTime.UtcNow;
        var companyId = await db.PasswordRecoveryRequests.AsNoTracking()
            .Where(r => r.TokenHash == tokenHash &&
                !r.Rejected &&
                r.ApprovedAt != null &&
                r.CompletedAt == null &&
                r.ExpiresAt > now &&
                db.Users.Any(u => u.Id == r.UserId && u.CompanyId == r.CompanyId && u.IsActive && u.StatusId == 1))
            .Select(r => (int?)r.CompanyId)
            .FirstOrDefaultAsync();

        if (!companyId.HasValue) return null;

        return await db.Companies.AsNoTracking()
            .Where(c => c.Id == companyId.Value && c.IsActive)
            .Select(c => new PasswordRecoveryBrandingDto(
                c.BusinessName,
                c.LogoUrl,
                c.PrimaryColorHex))
            .FirstOrDefaultAsync();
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

        var company = await db.Companies.AsNoTracking().FirstOrDefaultAsync(c =>
            c.Id == request.CompanyId && c.IsActive);
        if (company is null)
            return ServiceResult.Conflict("La empresa asociada a la solicitud no está disponible.");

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
            var emailBody = BuildRecoveryEmail(company.BusinessName, company.PrimaryColorHex, link);
            await SendEmailAsync(
                target.Email,
                "Recuperación de contraseña - OmniStock",
                emailBody,
                isHtml: true);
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

    private static string BuildRecoveryEmail(string companyName, string? configuredColor, string link)
    {
        var accent = IsHexColor(configuredColor) ? configuredColor!.Trim() : "#2474A6";
        var foreground = GetReadableForeground(accent);
        var safeCompany = WebUtility.HtmlEncode(companyName);
        var safeLink = WebUtility.HtmlEncode(link);

        return $$"""
            <!doctype html>
            <html lang="es">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <meta name="color-scheme" content="light">
              <title>Recuperación de contraseña - OmniStock</title>
            </head>
            <body style="margin:0;padding:0;background-color:#eef2f6;font-family:Segoe UI,Arial,sans-serif;color:#243342;">
              <div style="display:none;max-height:0;overflow:hidden;opacity:0;">
                Tu solicitud fue aprobada. Ya puedes crear una nueva contraseña para tu cuenta.
              </div>
              <table role="presentation" width="100%" cellspacing="0" cellpadding="0" border="0" style="background-color:#eef2f6;padding:32px 12px;">
                <tr>
                  <td align="center">
                    <table role="presentation" width="600" cellspacing="0" cellpadding="0" border="0" style="width:100%;max-width:600px;background-color:#ffffff;border:1px solid #dce4eb;border-radius:16px;overflow:hidden;">
                      <tr>
                        <td style="padding:24px 34px 20px;background-color:#14212c;">
                          <div style="font-size:12px;font-weight:800;letter-spacing:3px;color:#ffffff;">OMNISTOCK</div>
                          <div style="height:4px;width:58px;margin-top:14px;border-radius:4px;background-color:{{accent}};"></div>
                          <h1 style="margin:20px 0 0;color:#ffffff;font-size:25px;line-height:1.25;font-weight:700;">Tu recuperación está lista</h1>
                          <p style="margin:8px 0 0;color:#c2ced8;font-size:13px;line-height:1.6;">Recuperación segura de acceso</p>
                        </td>
                      </tr>
                      <tr>
                        <td style="padding:32px 34px 12px;">
                          <p style="margin:0 0 12px;color:#526273;font-size:14px;line-height:1.7;">Hola,</p>
                          <p style="margin:0 0 18px;color:#263747;font-size:15px;line-height:1.7;">
                            La solicitud de recuperación de tu cuenta en <strong>{{safeCompany}}</strong> fue aprobada.
                            Ya puedes establecer una nueva contraseña personal.
                          </p>
                          <table role="presentation" width="100%" cellspacing="0" cellpadding="0" border="0" style="margin:22px 0;background-color:#f5f7fa;border:1px solid #e2e8ef;border-left:4px solid {{accent}};border-radius:10px;">
                            <tr>
                              <td style="padding:16px 18px;">
                                <p style="margin:0 0 5px;color:#243342;font-size:13px;font-weight:700;">Este enlace es privado</p>
                                <p style="margin:0;color:#647384;font-size:12px;line-height:1.6;">Es válido durante <strong>30 minutos</strong> y solo puede utilizarse una vez. Por seguridad, no lo compartas con nadie.</p>
                              </td>
                            </tr>
                          </table>
                          <table role="presentation" cellspacing="0" cellpadding="0" border="0" align="center" style="margin:26px auto 22px;">
                            <tr>
                              <td align="center" bgcolor="{{accent}}" style="border-radius:9px;">
                                <a href="{{safeLink}}" target="_blank" style="display:inline-block;padding:14px 25px;border-radius:9px;background-color:{{accent}};color:{{foreground}};font-size:14px;font-weight:700;text-decoration:none;">
                                  Crear nueva contraseña
                                </a>
                              </td>
                            </tr>
                          </table>
                          <p style="margin:0 0 8px;color:#778594;font-size:12px;line-height:1.6;">
                            Si el botón no funciona, copia este enlace y pégalo en tu navegador:
                          </p>
                          <p style="margin:0 0 20px;font-size:12px;line-height:1.6;">
                            <a href="{{safeLink}}" target="_blank" style="color:#2474a6;text-decoration:underline;font-weight:600;">Abrir enlace de recuperación</a>
                          </p>
                          <p style="margin:0 0 24px;color:#647384;font-size:12px;line-height:1.7;">
                            Si no solicitaste este cambio, ignora este mensaje. Tu contraseña actual no cambiará mientras no completes el proceso.
                          </p>
                        </td>
                      </tr>
                      <tr>
                        <td style="padding:18px 34px;background-color:#f7f9fb;border-top:1px solid #e7edf2;text-align:center;">
                          <p style="margin:0;color:#607080;font-size:11px;line-height:1.6;">Mensaje automático de <strong>OmniStock</strong>.</p>
                          <p style="margin:4px 0 0;color:#8b98a5;font-size:10px;">© OmniStock · Protección de cuenta</p>
                        </td>
                      </tr>
                    </table>
                  </td>
                </tr>
              </table>
            </body>
            </html>
            """;
    }

    private static bool IsHexColor(string? value) =>
        value is { Length: 7 } &&
        value[0] == '#' &&
        value.AsSpan(1).ToArray().All(Uri.IsHexDigit);

    private static string GetReadableForeground(string color)
    {
        var channels = new[]
        {
            Convert.ToInt32(color.Substring(1, 2), 16) / 255d,
            Convert.ToInt32(color.Substring(3, 2), 16) / 255d,
            Convert.ToInt32(color.Substring(5, 2), 16) / 255d
        };
        var linear = channels.Select(channel =>
            channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4));
        var values = linear.ToArray();
        var luminance = 0.2126 * values[0] + 0.7152 * values[1] + 0.0722 * values[2];
        return luminance > 0.38 ? "#14212c" : "#ffffff";
    }
}
