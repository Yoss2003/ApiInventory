using System.Net.Mail;
using System.Net.Http.Json;
using InventoryAPI.Services.IServices;

namespace InventoryAPI.Services;

/// <summary>
/// Envío global de correo transaccional mediante la API HTTPS de Brevo.
/// Las credenciales y el remitente se resuelven exclusivamente en el backend.
/// </summary>
public sealed class BrevoEmailSender(
    IConfiguration configuration,
    IHttpClientFactory httpClientFactory,
    ILogger<BrevoEmailSender> logger) : IEmailSender
{
    private const string ClientName = "BrevoTransactionalEmail";
    private const string Endpoint = "https://api.brevo.com/v3/smtp/email";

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

        var payload = new Dictionary<string, object?>
        {
            ["sender"] = new { email = settings.SenderEmail, name = settings.SenderName },
            ["to"] = new[] { new { email = email.Recipient.Trim() } },
            ["subject"] = email.Subject,
            [email.IsHtml ? "htmlContent" : "textContent"] = email.Body
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint);
        request.Headers.TryAddWithoutValidation("api-key", settings.ApiKey);
        request.Headers.Accept.ParseAdd("application/json");
        request.Content = JsonContent.Create(payload);

        var client = httpClientFactory.CreateClient(ClientName);
        using var response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning(
                "Brevo rechazó el envío de correo transaccional. HTTP {StatusCode}.",
                (int)response.StatusCode);

            throw new HttpRequestException(
                $"El proveedor de correo rechazó el envío (HTTP {(int)response.StatusCode}).",
                null,
                response.StatusCode);
        }
    }

    private BrevoSettings? ResolveSettings()
    {
        var apiKey = configuration["Email:BrevoApiKey"]?.Trim();
        var senderEmail = Read("Email:SenderEmail", "PasswordRecovery:SenderEmail")?.Trim();

        if (string.IsNullOrWhiteSpace(apiKey) ||
            string.IsNullOrWhiteSpace(senderEmail))
            return null;

        MailAddress address;
        try
        {
            address = new MailAddress(senderEmail);
        }
        catch (FormatException)
        {
            return null;
        }

        var senderName = Read("Email:SenderName", "PasswordRecovery:SenderName");
        return new BrevoSettings(
            apiKey,
            address.Address,
            string.IsNullOrWhiteSpace(senderName) ? "OmniStock" : senderName.Trim());
    }

    private string? Read(string preferredKey, string legacyKey)
    {
        var preferred = configuration[preferredKey];
        return string.IsNullOrWhiteSpace(preferred)
            ? configuration[legacyKey]
            : preferred;
    }

    private sealed record BrevoSettings(
        string ApiKey,
        string SenderEmail,
        string SenderName);
}
