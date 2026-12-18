using System.ComponentModel.DataAnnotations;

namespace InventoryAPI.Models.DTO;

public sealed class SaveSunatConfigurationRequest
{
    [Required, RegularExpression("^(Beta|Production)$")]
    public string Environment { get; set; } = "Beta";

    [Required, RegularExpression("^(F|B)[0-9]{3}$")]
    public string InvoiceSeries { get; set; } = "F001";

    [Required, RegularExpression("^(F|B)[0-9]{3}$")]
    public string ReceiptSeries { get; set; } = "B001";

    [Range(1, 99999999)]
    public int NextInvoiceNumber { get; set; } = 1;

    [Range(1, 99999999)]
    public int NextReceiptNumber { get; set; } = 1;

    [Required, StringLength(100, MinimumLength = 5)]
    public string FiscalAddress { get; set; } = string.Empty;

    [Required, RegularExpression("^[0-9]{6}$")]
    public string Ubigeo { get; set; } = string.Empty;

    [Required, StringLength(30)]
    public string Department { get; set; } = string.Empty;

    [Required, StringLength(30)]
    public string Province { get; set; } = string.Empty;

    [Required, StringLength(30)]
    public string District { get; set; } = string.Empty;

    [StringLength(32)]
    public string? SolUser { get; set; }

    [StringLength(128)]
    public string? SolPassword { get; set; }

    [StringLength(1500000)]
    public string? CertificatePfxBase64 { get; set; }

    [StringLength(128)]
    public string? CertificatePassword { get; set; }

    public bool IsEnabled { get; set; }
}

public sealed record SunatConfigurationResponse(
    string IssuerRuc,
    string Environment,
    string InvoiceSeries,
    string ReceiptSeries,
    int NextInvoiceNumber,
    int NextReceiptNumber,
    string FiscalAddress,
    string Ubigeo,
    string Department,
    string Province,
    string District,
    decimal IgvRate,
    bool HasCredentials,
    bool IsConfigurationComplete,
    bool IsEnabled);
