using InventoryAPI.Models.Payments;

namespace InventoryAPI.Services.IServices;

/// <summary>
/// Provider-specific boundary for creating a browser checkout session.
/// Implementations own provider HTTP details and must not settle orders or create sales.
/// </summary>
public interface IPaymentProviderAdapter
{
    string ProviderCode { get; }

    Task<PaymentProviderAdapterResult<PaymentProviderCheckoutSession>> CreateCheckoutSessionAsync(
        PaymentProviderCheckoutRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Resolves the adapter registered for a payment provider without coupling application
/// services to a concrete provider implementation.
/// </summary>
public interface IPaymentProviderAdapterRegistry
{
    IPaymentProviderAdapter GetRequired(string providerCode);
    bool TryGet(string providerCode, out IPaymentProviderAdapter? adapter);
}

public sealed class PaymentProviderAdapterNotRegisteredException(string providerCode)
    : InvalidOperationException($"No existe un adaptador de pago registrado para el proveedor '{providerCode}'.");
