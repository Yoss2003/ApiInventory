using System.Net;
using System.Net.Http;
using System.Text.Json;
using InventoryAPI.Services;
using InventoryAPI.Services.IServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace InventoryAPI.Tests;

public sealed class BrevoEmailSenderTests
{
    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class RecordingHandler(HttpStatusCode statusCode = HttpStatusCode.Created)
        : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Request = request;
            Body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(statusCode);
        }
    }

    private static IConfiguration Configuration(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    [Fact]
    public async Task SendAsync_SendsHtmlThroughBrevoHttpsApi()
    {
        var handler = new RecordingHandler();
        var configuration = Configuration(new Dictionary<string, string?>
        {
            ["Email:BrevoApiKey"] = "server-api-secret",
            ["Email:SenderEmail"] = "no-reply@omnistock.example",
            ["Email:SenderName"] = "OmniStock"
        });
        var sender = new BrevoEmailSender(
            configuration,
            new StubHttpClientFactory(handler),
            NullLogger<BrevoEmailSender>.Instance);

        Assert.True(sender.IsConfigured);

        await sender.SendAsync(new OutboundEmail(
            "person@example.test",
            "Recuperación de contraseña",
            "<p>Enlace seguro</p>",
            IsHtml: true));

        Assert.NotNull(handler.Request);
        Assert.Equal(HttpMethod.Post, handler.Request.Method);
        Assert.Equal("https://api.brevo.com/v3/smtp/email", handler.Request.RequestUri?.ToString());
        Assert.Equal("server-api-secret", handler.Request.Headers.GetValues("api-key").Single());

        using var json = JsonDocument.Parse(handler.Body!);
        Assert.Equal("no-reply@omnistock.example", json.RootElement.GetProperty("sender").GetProperty("email").GetString());
        Assert.Equal("OmniStock", json.RootElement.GetProperty("sender").GetProperty("name").GetString());
        Assert.Equal("person@example.test", json.RootElement.GetProperty("to")[0].GetProperty("email").GetString());
        Assert.Equal("<p>Enlace seguro</p>", json.RootElement.GetProperty("htmlContent").GetString());
        Assert.False(json.RootElement.TryGetProperty("textContent", out _));
    }

    [Fact]
    public async Task SendAsync_UsesLegacySenderAddressAndPlainTextWhenConfigured()
    {
        var handler = new RecordingHandler();
        var configuration = Configuration(new Dictionary<string, string?>
        {
            ["Email:BrevoApiKey"] = "server-api-secret",
            ["PasswordRecovery:SenderEmail"] = "legacy@omnistock.example"
        });
        var sender = new BrevoEmailSender(
            configuration,
            new StubHttpClientFactory(handler),
            NullLogger<BrevoEmailSender>.Instance);

        await sender.SendAsync(new OutboundEmail(
            "person@example.test",
            "Aviso",
            "Mensaje de prueba"));

        using var json = JsonDocument.Parse(handler.Body!);
        Assert.Equal("legacy@omnistock.example", json.RootElement.GetProperty("sender").GetProperty("email").GetString());
        Assert.Equal("OmniStock", json.RootElement.GetProperty("sender").GetProperty("name").GetString());
        Assert.Equal("Mensaje de prueba", json.RootElement.GetProperty("textContent").GetString());
    }

    [Fact]
    public async Task SendAsync_WhenApiKeyIsMissing_FailsBeforeHttpRequest()
    {
        var handler = new RecordingHandler();
        var sender = new BrevoEmailSender(
            Configuration(new Dictionary<string, string?>
            {
                ["Email:SenderEmail"] = "no-reply@omnistock.example"
            }),
            new StubHttpClientFactory(handler),
            NullLogger<BrevoEmailSender>.Instance);

        Assert.False(sender.IsConfigured);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sender.SendAsync(new OutboundEmail("person@example.test", "Asunto", "Cuerpo")));
        Assert.Null(handler.Request);
    }

    [Fact]
    public async Task SendAsync_WhenBrevoRejectsRequest_ThrowsHttpException()
    {
        var handler = new RecordingHandler(HttpStatusCode.Unauthorized);
        var sender = new BrevoEmailSender(
            Configuration(new Dictionary<string, string?>
            {
                ["Email:BrevoApiKey"] = "invalid-key",
                ["Email:SenderEmail"] = "no-reply@omnistock.example"
            }),
            new StubHttpClientFactory(handler),
            NullLogger<BrevoEmailSender>.Instance);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            sender.SendAsync(new OutboundEmail("person@example.test", "Asunto", "Cuerpo")));

        Assert.Equal(HttpStatusCode.Unauthorized, exception.StatusCode);
    }
}
