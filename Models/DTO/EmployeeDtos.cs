using System.ComponentModel.DataAnnotations;

namespace InventoryAPI.Models.DTO;

public sealed record EmployeeReadDto(
    int Id,
    int? UserId,
    string? FirstName,
    string? LastName,
    string? DNI,
    int? Age,
    string? BirthDate,
    int? JobPositionId,
    string? JobPositionName,
    int? AreaId,
    string? AreaName,
    string? HireDate,
    int? ContractTypeId,
    string? ContractTypeName,
    int StatusId,
    int CompanyId,
    string? PictureUrl,
    bool IsActive,
    string Initial,
    string? Username,
    string? Email,
    bool? UserIsActive,
    string? SystemRoleName);

public sealed class EmployeeWriteDto
{
    public int? UserId { get; set; }

    [StringLength(150)]
    public string? FirstName { get; set; }

    [StringLength(150)]
    public string? LastName { get; set; }

    [StringLength(20)]
    public string? DNI { get; set; }

    public int? Age { get; set; }

    [StringLength(50)]
    public string? BirthDate { get; set; }

    public int? JobPositionId { get; set; }

    [StringLength(120)]
    public string? JobPositionName { get; set; }

    public int? AreaId { get; set; }

    [StringLength(120)]
    public string? AreaName { get; set; }

    [StringLength(50)]
    public string? HireDate { get; set; }

    public int? ContractTypeId { get; set; }

    [StringLength(120)]
    public string? ContractTypeName { get; set; }

    public int StatusId { get; set; }
    public bool IsActive { get; set; } = true;
}