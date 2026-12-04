using InventoryAPI.Services.IServices;

namespace InventoryAPI.Services;

/// <summary>
/// Immutable, case-insensitive registry for provider adapters. Duplicate or blank provider
/// codes fail at startup rather than selecting an arbitrary implementation.
/// </summary>
public sealed class PaymentProviderAdapterRegistry : IPaymentProviderAdapterRegistry
{
    private readonly IReadOnlyDictionary<string, IPaymentProviderAdapter> adapters;

    public PaymentProviderAdapterRegistry(IEnumerable<IPaymentProviderAdapter> registeredAdapters)
    {
        ArgumentNullException.ThrowIfNull(registeredAdapters);

        var map = new Dictionary<string, IPaymentProviderAdapter>(StringComparer.OrdinalIgnoreCase);
        foreach (var adapter in registeredAdapters)
        {
            if (adapter is null || string.IsNullOrWhiteSpace(adapter.ProviderCode))
                throw new InvalidOperationException("Todos los adaptadores de pago deben declarar un ProviderCode.");

            var providerCode = adapter.ProviderCode.Trim();
            if (!map.TryAdd(providerCode, adapter))
                throw new InvalidOperationException(
                    $"Hay más de un adaptador registrado para el proveedor '{providerCode}'.");
        }

        adapters = map;
    }

    public IPaymentProviderAdapter GetRequired(string providerCode)
    {
        if (TryGet(providerCode, out var adapter))
            return adapter!;

        throw new PaymentProviderAdapterNotRegisteredException(providerCode);
    }

    public bool TryGet(string providerCode, out IPaymentProviderAdapter? adapter)
    {
        adapter = null;
        return !string.IsNullOrWhiteSpace(providerCode) &&
            adapters.TryGetValue(providerCode.Trim(), out adapter);
    }
}
