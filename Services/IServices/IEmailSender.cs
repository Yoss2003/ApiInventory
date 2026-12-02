namespace InventoryAPI.Services.IServices;

public sealed record OutboundEmail(
    string Recipient,
    string Subject,
    string Body,
    bool IsHtml = false);

public sealed class SmtpServerOptions(
    string host,
    int port,
    string senderEmail,
    string senderName,
    string username,
    string password,
    bool enableSsl)
{
    public string Host { get; } = host;
    public int Port { get; } = port;
    public string SenderEmail { get; } = senderEmail;
    public string SenderName { get; } = senderName;
    public string Username { get; } = username;
    public string Password { get; } = password;
    public bool EnableSsl { get; } = enableSsl;
}

public interface IEmailSender
{
    bool IsConfigured { get; }

    Task SendAsync(OutboundEmail email, CancellationToken cancellationToken = default);
}

public interface ISmtpTransport
{
    Task SendAsync(
        SmtpServerOptions settings,
        OutboundEmail email,
        CancellationToken cancellationToken = default);
}
