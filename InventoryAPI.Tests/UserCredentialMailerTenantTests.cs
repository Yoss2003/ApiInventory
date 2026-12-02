using InventoryAPI.Services;
using InventoryAPI.Services.IServices;
using Microsoft.Extensions.Logging.Abstractions;

namespace InventoryAPI.Tests;

public sealed class UserCredentialMailerTenantTests
{
    private sealed class FakeEmailSender(bool configured = true) : IEmailSender
    {
        public bool IsConfigured { get; } = configured;
        public OutboundEmail? LastMessage { get; private set; }
        public Exception? Failure { get; set; }

        public Task SendAsync(OutboundEmail email, CancellationToken cancellationToken = default)
        {
            if (Failure is not null) throw Failure;
            LastMessage = email;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task IsConfiguredAsync_UsesOnlyTheGlobalSenderForEveryValidCompany()
    {
        var sender = new FakeEmailSender();
        var mailer = new UserCredentialMailer(sender, NullLogger<UserCredentialMailer>.Instance);

        Assert.True(await mailer.IsConfiguredAsync(1));
        Assert.True(await mailer.IsConfiguredAsync(82));
        Assert.False(await mailer.IsConfiguredAsync(0));
    }

    [Fact]
    public async Task SendAsync_UsesGlobalSenderAndEncodesCredentialValuesAsHtml()
    {
        var sender = new FakeEmailSender();
        var mailer = new UserCredentialMailer(sender, NullLogger<UserCredentialMailer>.Instance);

        var result = await mailer.SendAsync(
            7,
            "employee@example.test",
            "<script>alert(1)</script>",
            "<b>employee</b>",
            "a&b<secret>");

        Assert.True(result.Sent);
        Assert.NotNull(sender.LastMessage);
        Assert.Equal("employee@example.test", sender.LastMessage.Recipient);
        Assert.True(sender.LastMessage.IsHtml);
        Assert.Contains("&lt;script&gt;", sender.LastMessage.Body);
        Assert.Contains("&lt;b&gt;employee&lt;/b&gt;", sender.LastMessage.Body);
        Assert.Contains("a&amp;b&lt;secret&gt;", sender.LastMessage.Body);
        Assert.DoesNotContain("<script>", sender.LastMessage.Body);
    }

    [Fact]
    public async Task SendAsync_WhenGlobalSenderIsNotConfigured_DoesNotAttemptDelivery()
    {
        var sender = new FakeEmailSender(configured: false);
        var mailer = new UserCredentialMailer(sender, NullLogger<UserCredentialMailer>.Instance);

        var configured = await mailer.IsConfiguredAsync(5);
        var result = await mailer.SendAsync(5, "user@example.test", "User", "user", "temporary");

        Assert.False(configured);
        Assert.False(result.Sent);
        Assert.Contains("servicio global", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(sender.LastMessage);
    }

    [Fact]
    public async Task SendAsync_WhenTransportFails_ReturnsSafeRetryMessage()
    {
        var sender = new FakeEmailSender
        {
            Failure = new InvalidOperationException("private server diagnostic")
        };
        var mailer = new UserCredentialMailer(sender, NullLogger<UserCredentialMailer>.Instance);

        var result = await mailer.SendAsync(5, "user@example.test", "User", "user", "temporary");

        Assert.False(result.Sent);
        Assert.Contains("revisa", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private server diagnostic", result.Message);
    }
}
