namespace InventoryAPI.Models.Payments;

/// <summary>
/// Normalized approval evidence produced only after the provider notification has been
/// authenticated and reconciled. Browser callbacks must never construct or submit this object.
/// </summary>
public sealed record VerifiedPaymentApproval(
    int AttemptId,
    string MerchantCode,
    string ExternalReference,
    string ExternalTransactionId,
    decimal Amount,
    string Currency,
    string ProviderStatus);

public sealed record PaymentOrderSettlementResponse(
    int PaymentOrderId,
    int AttemptId,
    int SaleId,
    DateTime PaidAtUtc,
    bool Reused);
