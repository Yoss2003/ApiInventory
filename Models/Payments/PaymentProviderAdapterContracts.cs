namespace InventoryAPI.Models.Payments;

/// <summary>
/// Backend-only input for a provider adapter. CredentialsJson is decrypted in the API
/// process and must never be returned to a controller, serialized into a response, or logged.
/// </summary>
public sealed record PaymentProviderCheckoutRequest(
    string ProviderCode,
    string Environment,
    string MerchantCode,
    decimal Amount,
    string Currency,
    string OrderReference,
    string AttemptReference,
    string CredentialsJson);

/// <summary>
/// Provider-neutral values required by the public checkout client. Authorization is a
/// short-lived provider session token; KeyRsa is the public checkout parameter documented
/// by Izipay Web Core. Neither value is an account credential.
/// </summary>
public sealed record PaymentProviderCheckoutSession(
    string Authorization,
    string KeyRsa,
    DateTime? ExpiresAtUtc);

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
