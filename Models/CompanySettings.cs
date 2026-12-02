using System.ComponentModel.DataAnnotations;

namespace InventoryAPI.Models;

/// <summary>Configuración compartida por todos los usuarios de una empresa.</summary>
public sealed class CompanySettings
{
    [Key]
    public int Id { get; set; }

    public int CompanyId { get; set; }

    public int? DateFormatId { get; set; }
    public int? TimeZoneId { get; set; }

    public bool ApplyLateFee { get; set; }
    public float? LateFeePercentage { get; set; }
    public int? GraceDays { get; set; }

    [MaxLength(254)]
    public string? SmtpEmail { get; set; }

    // Se almacena protegido con ISecretProtector. Nunca se incluye en DTO de lectura.
    public string? SmtpPassword { get; set; }

    [MaxLength(254)]
    public string? SmtpApproverEmail { get; set; }

    public string? QrBilletera { get; set; }
}
