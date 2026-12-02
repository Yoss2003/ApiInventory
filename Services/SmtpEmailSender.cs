using System.Net.Mail;
using InventoryAPI.Services.IServices;

namespace InventoryAPI.Services;

/// <summary>
/// Único punto de configuración para el correo saliente de OmniStock.
/// Lee secretos exclusivamente desde la configuración del servidor.
/// </summary>
public sealed class SmtpEmailSender(
    IConfiguration configuration,
    ISmtpTransport transport) : IEmailSender
{
    public bool IsConfigured => ResolveSettings() is not null;

    public async Task SendAsync(
        OutboundEmail email,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(email);

        var settings = ResolveSettings();
        if (settings is null)
            throw new InvalidOperationException(
                "El servicio global de correo no está configurado en el servidor.");

        if (string.IsNullOrWhiteSpace(email.Recipient))
            throw new ArgumentException("El destinatario es obligatorio.", nameof(email));

        try
        {
            _ = new MailAddress(email.Recipient.Trim());
        }
        catch (FormatException)
        {
            throw new ArgumentException("El destinatario no es un correo válido.", nameof(email));
        }

        if (string.IsNullOrWhiteSpace(email.Subject))
            throw new ArgumentException("El asunto del correo es obligatorio.", nameof(email));

        await transport.SendAsync(
            settings,
            email with { Recipient = email.Recipient.Trim() },
            cancellationToken);
    }

    private SmtpServerOptions? ResolveSettings()
    {
        // Email:* es el nombre de configuración preferido. Se mantienen las claves
        // PasswordRecovery:* como alias para no obligar a rotar variables existentes
        // en el entorno desplegado durante esta migración.
        var host = Read("Email:SmtpHost", "PasswordRecovery:SmtpHost")?.Trim();
        var sender = Read("Email:SenderEmail", "PasswordRecovery:SenderEmail")?.Trim();
        var username = Read("Email:SmtpUser", "PasswordRecovery:SmtpUser");
        var password = Read("Email:SmtpPassword", "PasswordRecovery:SmtpPassword");

        if (string.IsNullOrWhiteSpace(host) ||
            Uri.CheckHostName(host) == UriHostNameType.Unknown ||
            string.IsNullOrWhiteSpace(sender) ||
            string.IsNullOrWhiteSpace(username) ||
            string.IsNullOrWhiteSpace(password))
            return null;

        var portValue = Read("Email:SmtpPort", "PasswordRecovery:SmtpPort");
        var port = 587;
        if (!string.IsNullOrWhiteSpace(portValue) &&
            (!int.TryParse(portValue, out port) || port is < 1 or > 65535))
            return null;

        var enableSslValue = Read("Email:EnableSsl", "PasswordRecovery:EnableSsl");
        var enableSsl = true;
        if (!string.IsNullOrWhiteSpace(enableSslValue) &&
            !bool.TryParse(enableSslValue, out enableSsl))
            return null;

        MailAddress senderAddress;
        try
        {
            senderAddress = new MailAddress(sender);
        }
        catch (FormatException)
        {
            return null;
        }

        var senderName = Read("Email:SenderName", "PasswordRecovery:SenderName");
        return new SmtpServerOptions(
            host,
            port,
            senderAddress.Address,
            string.IsNullOrWhiteSpace(senderName) ? "OmniStock" : senderName.Trim(),
            username.Trim(),
            password,
            enableSsl);
    }

    private string? Read(string preferredKey, string legacyKey)
    {
        var preferred = configuration[preferredKey];
        return string.IsNullOrWhiteSpace(preferred)
            ? configuration[legacyKey]
            : preferred;
    }
}
