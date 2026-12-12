using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace InventoryAPI.Models;

public static class SunatCpeTypes
{
    public const string Invoice = "01";
    public const string Receipt = "03";
}

public static class SunatCpeStatuses
{
    public const string WaitingConfiguration = "WaitingConfiguration";
    public const string Queued = "Queued";
    public const string Processing = "Processing";
    public const string Accepted = "Accepted";
    public const string Rejected = "Rejected";
    public const string Retry = "Retry";
    public const string ReviewRequired = "ReviewRequired";
}

public static class SunatEnvironments
{
    public const string Beta = "Beta";
    public const string Production = "Production";
}

/// <summary>Configuración tributaria por empresa. Los secretos se guardan cifrados en ProtectedCredentials.</summary>
public sealed class CompanySunatSettings
{
    [Key] public int Id { get; set; }
    public int CompanyId { get; set; }

    [Required, MaxLength(16)]
    public string Environment { get; set; } = SunatEnvironments.Beta;

    [Required, MaxLength(4)]
    public string InvoiceSeries { get; set; } = "F001";

    [Required, MaxLength(4)]
    public string ReceiptSeries { get; set; } = "B001";

    /// <summary>Siguiente correlativo reservado para cada serie tributaria.</summary>
    [Range(1, 99999999)]
    public int NextInvoiceNumber { get; set; } = 1;

    [Range(1, 99999999)]
    public int NextReceiptNumber { get; set; } = 1;

    [Required, MaxLength(100)]
    public string FiscalAddress { get; set; } = string.Empty;

    [Required, MaxLength(6)]
    public string Ubigeo { get; set; } = string.Empty;

    [Required, MaxLength(30)]
    public string Department { get; set; } = string.Empty;

    [Required, MaxLength(30)]
    public string Province { get; set; } = string.Empty;

    [Required, MaxLength(30)]
    public string District { get; set; } = string.Empty;

    [Column(TypeName = "numeric(5,2)")]
    public decimal IgvRate { get; set; } = 18m;

    [Required]
    public string ProtectedCredentials { get; set; } = string.Empty;

    public bool IsEnabled { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAtUtc { get; set; }
}

/// <summary>Comprobante solicitado para una venta y su estado de envío a SUNAT.</summary>
public sealed class SunatElectronicDocument
{
    [Key] public int Id { get; set; }
    public int CompanyId { get; set; }
    public int SaleId { get; set; }

    [Required, MaxLength(2)]
    public string DocumentType { get; set; } = SunatCpeTypes.Receipt;

    [Required, MaxLength(4)]
    public string Series { get; set; } = string.Empty;

    public int Number { get; set; }

    [Required, MaxLength(32)]
    public string Status { get; set; } = SunatCpeStatuses.WaitingConfiguration;

    /// <summary>Instantánea inmutable de emisor, cliente, artículos e impuestos para la emisión.</summary>
    [Required]
    [Column(TypeName = "jsonb")]
    public string SnapshotJson { get; set; } = "{}";

    /// <summary>XML firmado y comprobante de respuesta en base64, guardados para consulta/auditoría.</summary>
    public string? SignedXmlBase64 { get; set; }
    public string? CdrZipBase64 { get; set; }

    [MaxLength(32)]
    public string? ResponseCode { get; set; }

    [MaxLength(1000)]
    public string? ResponseMessage { get; set; }

    [MaxLength(2000)]
    public string? LastError { get; set; }

    public int AttemptCount { get; set; }
    public DateTime? NextAttemptAtUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? SubmittedAtUtc { get; set; }
    public DateTime? AcceptedAtUtc { get; set; }
}

/// <summary>Resumen diario de boletas enviado mediante sendSummary.</summary>
public sealed class SunatDailySummary
{
    [Key] public int Id { get; set; }
    public int CompanyId { get; set; }
    public DateOnly ReferenceDate { get; set; }
    public int SequenceNumber { get; set; }

    [Required, MaxLength(32)]
    public string Status { get; set; } = SunatCpeStatuses.Queued;

    [Required]
    [Column(TypeName = "jsonb")]
    public string SnapshotJson { get; set; } = "{}";

    public string? SignedXmlBase64 { get; set; }
    public string? CdrZipBase64 { get; set; }

    [MaxLength(120)]
    public string? Ticket { get; set; }

    [MaxLength(1000)]
    public string? ResponseMessage { get; set; }

    [MaxLength(2000)]
    public string? LastError { get; set; }

    public int AttemptCount { get; set; }
    public DateTime? NextAttemptAtUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? SubmittedAtUtc { get; set; }
    public DateTime? AcceptedAtUtc { get; set; }
}

public sealed class SunatDailySummaryDocument
{
    [Key] public int Id { get; set; }
    public int SummaryId { get; set; }
    public int ElectronicDocumentId { get; set; }
    public int CompanyId { get; set; }
}
