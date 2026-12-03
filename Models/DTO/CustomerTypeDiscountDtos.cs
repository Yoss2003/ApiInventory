using System.ComponentModel.DataAnnotations;

namespace InventoryAPI.Models.DTO;

public sealed record CustomerTypeDiscountReadDto(
    string CustomerType,
    string Label,
    decimal DiscountPercentage,
    bool IsActive,
    DateOnly? ValidFrom,
    DateOnly? ValidUntil);

public sealed class CustomerTypeDiscountWriteDto
{
    [Required, StringLength(30)]
    public string CustomerType { get; set; } = string.Empty;

    [Range(0, 100)]
    public decimal DiscountPercentage { get; set; }

    public bool IsActive { get; set; }
    public DateOnly? ValidFrom { get; set; }
    public DateOnly? ValidUntil { get; set; }
}
