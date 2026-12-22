using InventoryAPI.Models.Payments;
using InventoryAPI.Services;
using InventoryAPI.Services.IServices;

namespace InventoryAPI.Tests;

public sealed class PaymentProviderAdapterRegistryTests
{
    [Fact]
    public void Resolves_provider_codes_without_case_sensitivity_or_whitespace()
    {
        var adapter = new FakePaymentProviderAdapter("IZIPAY");
        var registry = new PaymentProviderAdapterRegistry([adapter]);

        var resolved = registry.GetRequired(" izipay ");

        Assert.Same(adapter, resolved);
    }

    [Fact]
    public void Returns_false_for_an_unregistered_provider()
    {
        var registry = new PaymentProviderAdapterRegistry([]);

        var found = registry.TryGet("IZIPAY", out var adapter);

        Assert.False(found);
        Assert.Null(adapter);
    }

    [Fact]
    public void Throws_a_safe_error_for_an_unregistered_provider()
    {
        var registry = new PaymentProviderAdapterRegistry([]);

        var exception = Assert.Throws<PaymentProviderAdapterNotRegisteredException>(
            () => registry.GetRequired("IZIPAY"));

        Assert.Contains("IZIPAY", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Rejects_duplicate_provider_registrations()
    {
        var adapters = new IPaymentProviderAdapter[]
        {
            new FakePaymentProviderAdapter("IZIPAY"),
            new FakePaymentProviderAdapter("izipay")
        };

        Assert.Throws<InvalidOperationException>(
            () => new PaymentProviderAdapterRegistry(adapters));
    }

    [Fact]
    public void Rejects_adapters_without_a_provider_code()
    {
        Assert.Throws<InvalidOperationException>(
            () => new PaymentProviderAdapterRegistry([new FakePaymentProviderAdapter(" ")]));
    }

    private sealed class FakePaymentProviderAdapter(string providerCode) : IPaymentProviderAdapter
    {
        public string ProviderCode { get; } = providerCode;

        public Task<PaymentProviderAdapterResult<PaymentProviderCheckoutSession>> CreateCheckoutSessionAsync(
            PaymentProviderCheckoutRequest request,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Test adapter only.");
    }
}
