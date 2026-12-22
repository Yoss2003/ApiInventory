using System.Text.Json.Serialization;

namespace InventoryAPI.Models.Payments;

/// <summary>
/// Backend-only input for a provider adapter. CredentialsJson is decrypted in the API
/// process and must never be returned to a controller, serialized, or logged.
/// </summary>
public sealed record PaymentProviderCheckoutRequest(
    string ProviderCode,
    string Environment,
    string MerchantCode,
    decimal Amount,
    string Currency,
    string OrderReference,
    string AttemptReference,
    [property: JsonIgnore] string CredentialsJson)
{
    public override string ToString() =>
        $"PaymentProviderCheckoutRequest {{ ProviderCode = {ProviderCode}, Environment = {Environment}, " +
        $"MerchantCode = {MerchantCode}, Amount = {Amount}, Currency = {Currency}, " +
        $"OrderReference = {OrderReference}, AttemptReference = {AttemptReference}, CredentialsJson = [REDACTED] }}";
}

/// <summary>
/// Normalized checkout values. Adapters may populate only values whose browser exposure
/// has been confirmed by the provider's account-specific contract. In particular, the
/// source and sensitivity classification of Izipay's keyRSA value remain unverified.
/// </summary>
public sealed record PaymentProviderCheckoutSession(
    string Authorization,
    string KeyRsa,
    DateTime? ExpiresAtUtc)
{
    public override string ToString() =>
        $"PaymentProviderCheckoutSession {{ Authorization = [REDACTED], KeyRsa = [REDACTED], " +
        $"ExpiresAtUtc = {ExpiresAtUtc:O} }}";
}

/// <summary>
/// A normalized adapter result. SafeMessage is suitable for controlled application output;
/// raw provider bodies, credentials, tokens and transport exceptions must not be placed here.
/// </summary>
public sealed record PaymentProviderAdapterResult<T>(
    bool IsSuccess,
    T? Value,
    string? ErrorCode,
    string? SafeMessage)
{
    public static PaymentProviderAdapterResult<T> Success(T value) =>
        new(true, value, null, null);

    public static PaymentProviderAdapterResult<T> Failure(string errorCode, string safeMessage) =>
        new(false, default, errorCode, safeMessage);
}
