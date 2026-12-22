using System.Net;
using System.Net.Mail;
using InventoryAPI.Services.IServices;

namespace InventoryAPI.Services;

/// <summary>Adaptador SMTP. La configuración y los mensajes se resuelven en SmtpEmailSender.</summary>
public sealed class SystemNetSmtpTransport : ISmtpTransport
{
    public async Task SendAsync(
        SmtpServerOptions settings,
        OutboundEmail email,
        CancellationToken cancellationToken = default)
    {
        using var client = new SmtpClient(settings.Host, settings.Port)
        {
            EnableSsl = settings.EnableSsl,
            Credentials = new NetworkCredential(settings.Username, settings.Password),
            DeliveryMethod = SmtpDeliveryMethod.Network,
            Timeout = 20000
        };

        using var message = new MailMessage(
            new MailAddress(settings.SenderEmail, settings.SenderName),
            new MailAddress(email.Recipient))
        {
            Subject = email.Subject,
            Body = email.Body,
            IsBodyHtml = email.IsHtml
        };

        await client.SendMailAsync(message, cancellationToken);
    }
}
