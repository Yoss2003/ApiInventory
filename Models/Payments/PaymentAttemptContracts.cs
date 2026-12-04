using System.ComponentModel.DataAnnotations;

namespace InventoryAPI.Models.Payments;

/// <summary>
/// Solicita preparar un intento local. El ambiente es explícito y la clave hace idempotente
/// la preparación; todavía no se envía ninguna solicitud al proveedor.
/// </summary>
public sealed class CreatePaymentAttemptRequest
{
    [Required]
    [RegularExpression("^(Sandbox|Production)$")]
    public string Environment { get; set; } = PaymentProviderEnvironment.Sandbox;

    [Required]
    public Guid OperationKey { get; set; }
}

public sealed record PaymentAttemptCreateResponse(
    int AttemptId,
    int AttemptNumber,
    string ProviderCode,
    string Environment,
    decimal Amount,
    string Currency,
    string Status,
    DateTime CreatedAtUtc,
    DateTime? OrderExpiresAtUtc,
    bool Reused);

public sealed record PaymentAttemptReadResponse(
    int AttemptId,
    int AttemptNumber,
    string ProviderCode,
    string Environment,
    decimal Amount,
    string Currency,
    string Status,
    DateTime CreatedAtUtc,
    DateTime? ExpiresAtUtc,
    DateTime? CompletedAtUtc,
    DateTime? OrderExpiresAtUtc);


/// <summary>
/// Internal dispatch result. Contains no provider token, credentials or external payload.
/// Pending has already been committed when this contract is returned.
/// </summary>
public sealed record PaymentAttemptDispatchResponse(
    int AttemptId,
    int AttemptNumber,
    string ProviderCode,
    string Environment,
    decimal Amount,
    string Currency,
    string Status);
