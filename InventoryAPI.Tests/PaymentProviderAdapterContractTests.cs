using InventoryAPI.Models.Payments;

namespace InventoryAPI.Tests;

public sealed class PaymentProviderAdapterContractTests
{
    [Fact]
    public void Checkout_request_does_not_expose_credentials_in_string_representation()
    {
        var request = new PaymentProviderCheckoutRequest(
            "IZIPAY",
            PaymentProviderEnvironment.Sandbox,
            "merchant-test",
            12.50m,
            "PEN",
            "order-reference",
            "attempt-reference",
            """{"apiKey":"credential-secret"}""");

        Assert.DoesNotContain("credential-secret", request.ToString(), StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", request.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Checkout_session_does_not_expose_session_values_in_string_representation()
    {
        var session = new PaymentProviderCheckoutSession(
            "session-token-secret",
            "key-rsa-sensitive-value",
            DateTime.UtcNow.AddMinutes(5));

        Assert.DoesNotContain("session-token-secret", session.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("key-rsa-sensitive-value", session.ToString(), StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", session.ToString(), StringComparison.Ordinal);
    }
}
