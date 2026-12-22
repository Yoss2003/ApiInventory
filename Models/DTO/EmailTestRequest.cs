using System.ComponentModel.DataAnnotations;

namespace InventoryAPI.Models.DTO;

public sealed class EmailTestRequest
{
    [Required]
    [EmailAddress]
    [MaxLength(254)]
    public string Email { get; set; } = string.Empty;
}
