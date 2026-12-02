using System.Net;
using InventoryAPI.Services.IServices;

namespace InventoryAPI.Services;

/// <summary>Envío de credenciales temporales por el transporte global de OmniStock.</summary>
public sealed class UserCredentialMailer(
    IEmailSender emailSender,
    ILogger<UserCredentialMailer> logger) : IUserCredentialMailer
{
    public static string NewTemporaryPassword() =>
        Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));

    public Task<bool> IsConfiguredAsync(int companyId) =>
        Task.FromResult(companyId > 0 && emailSender.IsConfigured);

    public async Task<(bool Sent, string Message)> SendAsync(
        int companyId,
        string recipientEmail,
        string firstName,
        string username,
        string password)
    {
        if (companyId <= 0)
            return (false, "La empresa indicada no es válida.");
        if (string.IsNullOrWhiteSpace(recipientEmail))
            return (false, "El usuario debe tener un correo válido.");
        if (!emailSender.IsConfigured)
            return (false, "El servicio global de correo no está configurado en el servidor.");

        var safeName = WebUtility.HtmlEncode(firstName);
        var safeUser = WebUtility.HtmlEncode(username);
        var safePassword = WebUtility.HtmlEncode(password);
        var html = $"""
          <div style="font-family:Segoe UI,Arial,sans-serif;max-width:600px;margin:auto;padding:28px;
                      border:1px solid #dce4ea;border-radius:12px;background:#f9fbfd;color:#293845">
            <h2 style="text-align:center;color:#2474a6">Bienvenido a OmniStock, {safeName}</h2>
            <p>Se ha creado tu cuenta de acceso. Estas son tus credenciales temporales:</p>
            <div style="border:1px solid #dce4ea;border-radius:9px;background:white;
                        padding:18px;text-align:center">
              <p><b>Usuario:</b> {safeUser}</p>
              <p><b>Contraseña temporal:</b> <code style="font-size:16px">{safePassword}</code></p>
            </div>
            <p style="padding:12px;border-left:4px solid #e4a63c;background:#fff4db">
              Cambia esta contraseña obligatoriamente al ingresar por primera vez.
              Nunca compartas tus credenciales. Si no solicitaste esta cuenta, contacta al administrador.
            </p>
            <p style="font-size:12px;color:#748390;text-align:center">Correo automático de OmniStock.</p>
          </div>
          """;

        try
        {
            await emailSender.SendAsync(new OutboundEmail(
                recipientEmail.Trim(),
                "Bienvenido a OmniStock — credenciales temporales",
                html,
                IsHtml: true));
            return (true, "Se enviaron las credenciales al correo del usuario.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Fallo al enviar credenciales por correo global para empresa {CompanyId} (tipo {ErrorType})",
                companyId,
                ex.GetType().Name);
            return (false, DescribeDeliveryFailure(ex));
        }
    }

    private static string DescribeDeliveryFailure(Exception error)
    {
        const string retry =
            " La cuenta y su inventario siguen creados. Corrige el correo del servidor y vuelve a enviar las credenciales.";
        if (error is System.Net.Mail.SmtpFailedRecipientException)
            return "El servidor de correo rechazó al destinatario. Revisa que el correo sea correcto." + retry;

        if (error is System.Net.Mail.SmtpException smtp)
        {
            var raw = smtp.Message ?? string.Empty;
            if (raw.Contains("5.7.8", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("5.7.9", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("authentication", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("credentials", StringComparison.OrdinalIgnoreCase))
                return "El servidor de correo rechazó la autenticación. Revisa las credenciales globales del servidor." + retry;
        }

        return "No se confirmó el envío del correo. Revisa la configuración y los registros de la API." + retry;
    }
}