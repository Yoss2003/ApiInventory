using System.ComponentModel.DataAnnotations;

namespace InventoryAPI.Models.Payments;

/// <summary>Datos del POS para iniciar un checkout QR. El importe final siempre se recalcula en la API.</summary>
public sealed record CreateQrPaymentOrderRequest(
    [Range(1, int.MaxValue)] int ArticleId,
    [Range(0.0001, double.MaxValue)] decimal Quantity,
    [Range(0, double.MaxValue)] decimal UnitPrice,
    [StringLength(255)] string? CustomerName,
    [StringLength(500)] string? Notes,
    Guid OperationKey,
    List<int>? DetailIds,
    int? CustomerId,
    int? CustomerBenefitId);

/// <summary>
/// Snapshot de entrada y de venta calculada. Se persiste dentro de PaymentOrder para que
/// ninguna confirmación posterior dependa de datos reenviados o modificados por Angular.
/// </summary>
public sealed record PaymentOrderSaleSnapshot(
    int UserId,
    int CompanyId,
    Guid OperationKey,
    int ArticleId,
    decimal Quantity,
    decimal RequestedUnitPrice,
    decimal UnitPrice,
    decimal TotalAmount,
    string CustomerName,
    int? CustomerId,
    string? Notes,
    int? CustomerBenefitId,
    string? BenefitName,
    string? BenefitType,
    string? BenefitDescription,
    decimal? BenefitValue,
    decimal DiscountAmount,
    int[] DetailIds,
    string RequestFingerprint);

public sealed record PaymentOrderCreateResponse(
    Guid PublicId,
    decimal Amount,
    string Currency,
    string Status,
    DateTime CreatedAtUtc,
    DateTime? ExpiresAtUtc,
    int ItemCount,
    bool Reused);

public sealed record PaymentOrderReadResponse(
    Guid PublicId,
    decimal Amount,
    string Currency,
    string Status,
    DateTime CreatedAtUtc,
    DateTime? ExpiresAtUtc,
    DateTime? PaidAtUtc,
    DateTime? CancelledAtUtc,
    IReadOnlyCollection<PaymentOrderReadItem> Items);

public sealed record PaymentOrderReadItem(
    int ArticleId,
    string? ArticleName,
    string? ArticleCode,
    decimal Quantity,
    decimal UnitPrice,
    decimal LineTotal,
    string TrackingMode);
