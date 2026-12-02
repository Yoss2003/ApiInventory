using InventoryAPI.Services;
using InventoryAPI.Services.IServices;
using Microsoft.Extensions.Configuration;

namespace InventoryAPI.Tests;

public sealed class SmtpEmailSenderTests
{
    private sealed class RecordingTransport : ISmtpTransport
    {
        public SmtpServerOptions? Settings { get; private set; }
        public OutboundEmail? Message { get; private set; }
        public Exception? Failure { get; set; }

        public Task SendAsync(
            SmtpServerOptions settings,
            OutboundEmail email,
            CancellationToken cancellationToken = default)
        {
            Settings = settings;
            Message = email;
            if (Failure is not null) throw Failure;
            return Task.CompletedTask;
        }
    }

    private static IConfiguration Configuration(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    [Fact]
    public async Task SendAsync_UsesPreferredGlobalEmailConfiguration()
    {
        var config = Configuration(new Dictionary<string, string?>
        {
            ["Email:SmtpHost"] = "smtp.global.example",
            ["Email:SmtpPort"] = "465",
            ["Email:SenderEmail"] = "no-reply@omnistock.example",
            ["Email:SenderName"] = "OmniStock Platform",
            ["Email:SmtpUser"] = "smtp-user",
            ["Email:SmtpPassword"] = "server-secret",
            ["Email:EnableSsl"] = "true",
            ["PasswordRecovery:SmtpHost"] = "legacy.example"
        });
        var transport = new RecordingTransport();
        var sender = new SmtpEmailSender(config, transport);

        Assert.True(sender.IsConfigured);
        await sender.SendAsync(new OutboundEmail(
            "person@example.test",
            "Subject",
            "Body"));

        Assert.NotNull(transport.Settings);
        Assert.Equal("smtp.global.example", transport.Settings.Host);
        Assert.Equal(465, transport.Settings.Port);
        Assert.Equal("no-reply@omnistock.example", transport.Settings.SenderEmail);
        Assert.Equal("OmniStock Platform", transport.Settings.SenderName);
        Assert.Equal("smtp-user", transport.Settings.Username);
        Assert.Equal("server-secret", transport.Settings.Password);
        Assert.True(transport.Settings.EnableSsl);
        Assert.Equal("person@example.test", transport.Message?.Recipient);
    }

    [Fact]
    public async Task SendAsync_SupportsExistingPasswordRecoveryEnvironmentKeysDuringTransition()
    {
        var config = Configuration(new Dictionary<string, string?>
        {
            ["PasswordRecovery:SmtpHost"] = "smtp.legacy-config.example",
            ["PasswordRecovery:SmtpPort"] = "587",
            ["PasswordRecovery:SenderEmail"] = "mail@omnistock.example",
            ["PasswordRecovery:SmtpUser"] = "legacy-user",
            ["PasswordRecovery:SmtpPassword"] = "legacy-secret"
        });
        var transport = new RecordingTransport();
        var sender = new SmtpEmailSender(config, transport);

        Assert.True(sender.IsConfigured);
        await sender.SendAsync(new OutboundEmail("person@example.test", "Subject", "Body"));

        Assert.Equal("smtp.legacy-config.example", transport.Settings?.Host);
        Assert.Equal("legacy-secret", transport.Settings?.Password);
        Assert.Equal(587, transport.Settings?.Port);
    }

    [Fact]
    public async Task SendAsync_UsesDocumentedDefaultsForPortSslAndSenderName()
    {
        var config = Configuration(new Dictionary<string, string?>
        {
            ["Email:SmtpHost"] = "smtp.global.example",
            ["Email:SenderEmail"] = "mail@omnistock.example",
            ["Email:SmtpUser"] = "account",
            ["Email:SmtpPassword"] = "secret"
        });
        var transport = new RecordingTransport();
        var sender = new SmtpEmailSender(config, transport);

        Assert.True(sender.IsConfigured);
        await sender.SendAsync(new OutboundEmail("person@example.test", "Subject", "Body"));

        Assert.Equal(587, transport.Settings?.Port);
        Assert.True(transport.Settings?.EnableSsl);
        Assert.Equal("OmniStock", transport.Settings?.SenderName);
    }

    [Fact]
    public void IsConfigured_ReturnsFalseForInvalidPortOrSenderAddress()
    {
        var invalidPort = new SmtpEmailSender(Configuration(new Dictionary<string, string?>
        {
            ["Email:SmtpHost"] = "smtp.global.example",
            ["Email:SmtpPort"] = "70000",
            ["Email:SenderEmail"] = "mail@omnistock.example",
            ["Email:SmtpUser"] = "account",
            ["Email:SmtpPassword"] = "secret"
        }), new RecordingTransport());

        var invalidSender = new SmtpEmailSender(Configuration(new Dictionary<string, string?>
        {
            ["Email:SmtpHost"] = "smtp.global.example",
            ["Email:SenderEmail"] = "not-an-email",
            ["Email:SmtpUser"] = "account",
            ["Email:SmtpPassword"] = "secret"
        }), new RecordingTransport());

        Assert.False(invalidPort.IsConfigured);
        Assert.False(invalidSender.IsConfigured);
    }

    [Fact]
    public async Task SendAsync_WhenConfigurationIsIncomplete_FailsBeforeTransport()
    {
        var transport = new RecordingTransport();
        var sender = new SmtpEmailSender(Configuration(new Dictionary<string, string?>()), transport);

        Assert.False(sender.IsConfigured);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sender.SendAsync(new OutboundEmail("person@example.test", "Subject", "Body")));
        Assert.Null(transport.Message);
    }

    [Fact]
    public async Task SendAsync_RejectsInvalidRecipientBeforeTransport()
    {
        var config = Configuration(new Dictionary<string, string?>
        {
            ["Email:SmtpHost"] = "smtp.example",
            ["Email:SenderEmail"] = "no-reply@example.test",
            ["Email:SmtpUser"] = "account",
            ["Email:SmtpPassword"] = "secret"
        });
        var transport = new RecordingTransport();
        var sender = new SmtpEmailSender(config, transport);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            sender.SendAsync(new OutboundEmail("not-an-email", "Subject", "Body")));
        Assert.Null(transport.Message);
    }

    [Fact]
    public async Task SendAsync_PropagatesTransportFailureToCallingWorkflow()
    {
        var config = Configuration(new Dictionary<string, string?>
        {
            ["Email:SmtpHost"] = "smtp.example",
            ["Email:SenderEmail"] = "no-reply@example.test",
            ["Email:SmtpUser"] = "account",
            ["Email:SmtpPassword"] = "secret"
        });
        var transport = new RecordingTransport { Failure = new IOException("connection refused") };
        var sender = new SmtpEmailSender(config, transport);

        await Assert.ThrowsAsync<IOException>(() =>
            sender.SendAsync(new OutboundEmail("person@example.test", "Subject", "Body")));
    }
}
