using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace InventoryAPI.Models.Payments;

/// <summary>
/// Credenciales de afiliación de un comercio para un proveedor de pagos.
/// ProtectedCredentials debe contener exclusivamente un valor cifrado por el backend.
/// </summary>
public sealed class CompanyPaymentAccount
{
    [Key]
    public int Id { get; set; }

    public int CompanyId { get; set; }

    [Required, MaxLength(32)]
    public string ProviderCode { get; set; } = PaymentProviderCodes.Izipay;

    [Required, MaxLength(16)]
    public string Environment { get; set; } = PaymentProviderEnvironment.Sandbox;

    [Required, MaxLength(100)]
    public string MerchantCode { get; set; } = string.Empty;

    [Required]
    public string ProtectedCredentials { get; set; } = string.Empty;

    [Required, MaxLength(24)]
    public string Status { get; set; } = CompanyPaymentAccountStatus.PendingSetup;

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAtUtc { get; set; }
}

/// <summary>
/// Checkout persistente. No representa una venta completada hasta que SaleId sea asignado.
/// </summary>
public sealed class PaymentOrder
{
    [Key]
    public int Id { get; set; }

    public Guid PublicId { get; set; } = Guid.NewGuid();
    public int CompanyId { get; set; }
    public int CreatedByUserId { get; set; }
    public Guid IdempotencyKey { get; set; }

    [Column(TypeName = "numeric(18,2)")]
    public decimal Amount { get; set; }

    [Required, MaxLength(3)]
    public string Currency { get; set; } = "PEN";

    [Required, MaxLength(32)]
    public string Status { get; set; } = PaymentOrderStatus.Created;

    public int? CustomerId { get; set; }

    [MaxLength(255)]
    public string? CustomerName { get; set; }

    [MaxLength(500)]
    public string? Notes { get; set; }

    /// <summary>Snapshot validado por la API para materializar la venta sin confiar en el navegador.</summary>
    [Required]
    public string SaleSnapshotJson { get; set; } = "{}";

    public int? SaleId { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? ExpiresAtUtc { get; set; }
    public DateTime? PaidAtUtc { get; set; }
    public DateTime? CancelledAtUtc { get; set; }

    /// <summary>Token de concurrencia optimista para transiciones del estado de la orden.</summary>
    public int Version { get; set; }
}

/// <summary>Snapshot de una línea de inventario asociada a un checkout.</summary>
public sealed class PaymentOrderItem
{
    [Key]
    public int Id { get; set; }

    public int PaymentOrderId { get; set; }
    public int CompanyId { get; set; }
    public int ArticleId { get; set; }

    [Column(TypeName = "numeric(18,2)")]
    public decimal Quantity { get; set; }

    [Column(TypeName = "numeric(18,6)")]
    public decimal UnitPrice { get; set; }

    [Column(TypeName = "numeric(18,2)")]
    public decimal LineTotal { get; set; }

    [Required, MaxLength(24)]
    public string TrackingModeSnapshot { get; set; } = "Standard";

    [MaxLength(250)]
    public string? ArticleNameSnapshot { get; set; }

    [MaxLength(100)]
    public string? ArticleCodeSnapshot { get; set; }
}

/// <summary>Intento individual de cobro ante un proveedor.</summary>
public sealed class PaymentAttempt
{
    [Key]
    public int Id { get; set; }

    public int PaymentOrderId { get; set; }
    public int CompanyId { get; set; }
    public int CompanyPaymentAccountId { get; set; }

    [Required, MaxLength(32)]
    public string ProviderCode { get; set; } = PaymentProviderCodes.Izipay;

    public int AttemptNumber { get; set; }
    public Guid IdempotencyKey { get; set; }

    [Required, MaxLength(32)]
    public string Status { get; set; } = PaymentAttemptStatus.Created;

    [MaxLength(120)]
    public string? ExternalReference { get; set; }

    [MaxLength(120)]
    public string? ExternalTransactionId { get; set; }

    [MaxLength(64)]
    public string? ProviderStatus { get; set; }

    [Column(TypeName = "numeric(18,2)")]
    public decimal Amount { get; set; }

    [Required, MaxLength(3)]
    public string Currency { get; set; } = "PEN";

    /// <summary>Respuesta saneada del proveedor; nunca debe contener secretos ni datos de tarjeta.</summary>
    [Column(TypeName = "jsonb")]
    public string? ProviderResponseJson { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? ExpiresAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
}

/// <summary>
/// Reserva persistente de cantidad o de una unidad serializada mientras un checkout puede cobrarse.
/// No modifica Article.Stock ni crea movimientos.
/// </summary>
public sealed class InventoryReservation
{
    [Key]
    public int Id { get; set; }

    public int PaymentOrderId { get; set; }
    public int CompanyId { get; set; }
    public int ArticleId { get; set; }
    public int? ArticleDetailId { get; set; }
    /// <summary>Almacén que respalda físicamente esta reserva; null para inventarios maestros o reservas históricas no asignadas.</summary>
    public int? WarehouseId { get; set; }

    [Column(TypeName = "numeric(18,2)")]
    public decimal Quantity { get; set; }

    [Required, MaxLength(16)]
    public string Status { get; set; } = InventoryReservationStatus.Active;

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAtUtc { get; set; }
    public DateTime? ReleasedAtUtc { get; set; }
    public DateTime? ConsumedAtUtc { get; set; }
}

public static class PaymentProviderCodes
{
    public const string Izipay = "IZIPAY";
}

public static class PaymentProviderEnvironment
{
    public const string Sandbox = "Sandbox";
    public const string Production = "Production";
}

public static class CompanyPaymentAccountStatus
{
    public const string PendingSetup = "PendingSetup";
    public const string Active = "Active";
    public const string Suspended = "Suspended";
    public const string Disconnected = "Disconnected";
}

public static class PaymentOrderStatus
{
    public const string Created = "Created";
    public const string AwaitingPayment = "AwaitingPayment";
    public const string Paid = "Paid";
    public const string Failed = "Failed";
    public const string Expired = "Expired";
    public const string Cancelled = "Cancelled";
    public const string PendingManualVerification = "PendingManualVerification";
    public const string ReviewRequired = "ReviewRequired";
}

public static class PaymentAttemptStatus
{
    public const string Created = "Created";
    public const string Pending = "Pending";
    public const string Approved = "Approved";
    public const string Rejected = "Rejected";
    public const string Expired = "Expired";
    public const string Cancelled = "Cancelled";
    public const string ReviewRequired = "ReviewRequired";
}

public static class InventoryReservationStatus
{
    public const string Active = "Active";
    public const string Consumed = "Consumed";
    public const string Released = "Released";
}
