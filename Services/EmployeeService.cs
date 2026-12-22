using InventoryAPI.Models;
using InventoryAPI.Models.DTO;
using InventoryAPI.Repositories;
using InventoryAPI.Repositories.IRepositories;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Services
{
    public class EmployeeService(IWorkFlow workFlow) : WorkContainer<Employee>(workFlow), IEmployeeService
    {
        private static EmployeeReadDto ToReadDto(Employee e) => new(
            e.Id,
            e.UserId,
            e.FirstName,
            e.LastName,
            e.DNI,
            e.Age,
            e.BirthDate,
            e.JobPositionId,
            e.JobPositionName,
            e.AreaId,
            e.AreaName,
            e.HireDate,
            e.ContractTypeId,
            e.ContractTypeName,
            e.StatusId,
            e.CompanyId,
            e.User?.ProfilePictureUrl ?? e.PictureUrl,
            e.IsActive,
            e.Initial,
            e.User?.Username,
            e.User?.Email,
            e.User?.IsActive,
            e.User?.Role?.Name);

        public async Task<List<EmployeeReadDto>> GetEmployeesByCompanyAsync(int companyId, bool includeInactive = false)
        {
            var employees = await _workFlow.Repository<Employee>()
                .Query(asNoTracking: true)
                .Include(e => e.User)
                    .ThenInclude(u => u!.Role)
                .Where(e => e.CompanyId == companyId && (includeInactive || e.IsActive))
                .OrderBy(e => e.LastName)
                .ThenBy(e => e.FirstName)
                .ToListAsync();

            return [.. employees.Select(ToReadDto)];
        }

        public async Task<EmployeeReadDto?> GetByIdInCompanyAsync(int id, int companyId, bool includeInactive = false)
        {
            var emp = await _workFlow.Repository<Employee>()
                .Query(asNoTracking: true)
                .Include(e => e.User)
                    .ThenInclude(u => u!.Role)
                .FirstOrDefaultAsync(e => e.Id == id && e.CompanyId == companyId && (includeInactive || e.IsActive));

            return emp is null ? null : ToReadDto(emp);
        }

        public async Task<ServiceResult> CreateInCompanyAsync(EmployeeWriteDto dto, int companyId)
        {
            if (dto.UserId.HasValue && dto.UserId.Value > 0)
            {
                var userInCompany = await _workFlow.Repository<User>()
                    .Query(asNoTracking: true)
                    .AnyAsync(u => u.Id == dto.UserId.Value && u.CompanyId == companyId);
                if (!userInCompany)
                    return ServiceResult.BadRequest("El usuario vinculado no pertenece a esta empresa.");
            }

            var employee = new Employee
            {
                UserId = dto.UserId,
                FirstName = dto.FirstName?.Trim(),
                LastName = dto.LastName?.Trim(),
                DNI = dto.DNI?.Trim(),
                Age = dto.Age,
                BirthDate = dto.BirthDate?.Trim(),
                JobPositionId = dto.JobPositionId,
                JobPositionName = dto.JobPositionName?.Trim(),
                AreaId = dto.AreaId,
                AreaName = dto.AreaName?.Trim(),
                HireDate = dto.HireDate?.Trim(),
                ContractTypeId = dto.ContractTypeId,
                ContractTypeName = dto.ContractTypeName?.Trim(),
                StatusId = dto.StatusId,
                CompanyId = companyId,
                IsActive = dto.IsActive
            };

            if (!await CreateAsync(employee))
                return ServiceResult.BadRequest("No se pudo crear el empleado.");

            return ServiceResult.Created(ToReadDto(employee));
        }

        public async Task<ServiceResult> UpdateInCompanyAsync(int id, EmployeeWriteDto dto, int companyId)
        {
            var existingEmployee = await _workFlow.Repository<Employee>()
                .Query(asNoTracking: false)
                .FirstOrDefaultAsync(e => e.Id == id && e.CompanyId == companyId);

            if (existingEmployee is null) return ServiceResult.NotFound();

            existingEmployee.FirstName = dto.FirstName?.Trim();
            existingEmployee.LastName = dto.LastName?.Trim();
            existingEmployee.DNI = dto.DNI?.Trim();
            existingEmployee.Age = dto.Age;
            existingEmployee.BirthDate = dto.BirthDate?.Trim();
            existingEmployee.JobPositionId = dto.JobPositionId;
            existingEmployee.JobPositionName = dto.JobPositionName?.Trim();
            existingEmployee.AreaId = dto.AreaId;
            existingEmployee.AreaName = dto.AreaName?.Trim();
            existingEmployee.HireDate = dto.HireDate?.Trim();
            existingEmployee.ContractTypeId = dto.ContractTypeId;
            existingEmployee.ContractTypeName = dto.ContractTypeName?.Trim();
            existingEmployee.StatusId = dto.StatusId;
            existingEmployee.IsActive = dto.IsActive;

            _workFlow.Repository<Employee>().Update(existingEmployee);
            await _workFlow.CompleteAsync();
            return ServiceResult.NoContent();
        }

        public async Task<ServiceResult> UpdateEmployeeWithUserInCompanyAsync(int id, EmployeeUpdateDTO dto, int companyId)
        {
            if (dto?.Employee is null || id != dto.Employee.Id)
                return ServiceResult.BadRequest("Datos inválidos o ID no coincide.");

            var employeeDb = await _workFlow.Repository<Employee>()
                .Query(asNoTracking: false)
                .FirstOrDefaultAsync(e => e.Id == id && e.CompanyId == companyId);

            if (employeeDb is null)
                return ServiceResult.NotFound("Empleado no encontrado en tu empresa.");

            employeeDb.FirstName = dto.Employee.FirstName?.Trim();
            employeeDb.LastName = dto.Employee.LastName?.Trim();
            employeeDb.DNI = dto.Employee.DNI?.Trim();
            employeeDb.JobPositionId = dto.Employee.JobPositionId;
            employeeDb.JobPositionName = dto.Employee.JobPositionName?.Trim();
            employeeDb.AreaId = dto.Employee.AreaId;
            employeeDb.AreaName = dto.Employee.AreaName?.Trim();
            employeeDb.HireDate = dto.Employee.HireDate?.Trim();
            employeeDb.ContractTypeId = dto.Employee.ContractTypeId;
            employeeDb.ContractTypeName = dto.Employee.ContractTypeName?.Trim();

            if (employeeDb.UserId.HasValue && employeeDb.UserId > 0 && !string.IsNullOrWhiteSpace(dto.UpdatedEmail))
            {
                var userDb = await _workFlow.Repository<User>()
                    .Query(asNoTracking: false)
                    .FirstOrDefaultAsync(u => u.Id == employeeDb.UserId.Value && u.CompanyId == companyId);

                if (userDb is not null)
                {
                    userDb.Email = dto.UpdatedEmail.Trim();
                    _workFlow.Repository<User>().Update(userDb);
                }
            }

            _workFlow.Repository<Employee>().Update(employeeDb);
            await _workFlow.CompleteAsync();
            return ServiceResult.Ok(new { mensaje = "Empleado y usuario actualizados correctamente." });
        }

        public async Task<ServiceResult> DeleteInCompanyAsync(int id, int companyId)
        {
            var existingEmployee = await _workFlow.Repository<Employee>()
                .Query(asNoTracking: false)
                .Include(e => e.User)
                .FirstOrDefaultAsync(e => e.Id == id && e.CompanyId == companyId);

            if (existingEmployee is null) return ServiceResult.NotFound();

            // La baja laboral no revoca el acceso de la cuenta. Esa responsabilidad
            // pertenece a Gestión de usuarios y se administra por separado.
            existingEmployee.IsActive = false;

            _workFlow.Repository<Employee>().Update(existingEmployee);
            await _workFlow.CompleteAsync();
            return ServiceResult.NoContent();
        }

        public async Task<(bool Success, string Message)> UpdateEmployeeWithUserAsync(int id, EmployeeUpdateDTO dto)
        {
            if (dto?.Employee is null || dto.Employee.CompanyId <= 0)
                return (false, "Empresa inválida.");

            var result = await UpdateEmployeeWithUserInCompanyAsync(id, dto, dto.Employee.CompanyId);
            return result.Status == ServiceStatus.Ok
                ? (true, "Empleado y usuario actualizados correctamente.")
                : (false, result.Error ?? "No se pudo actualizar.");
        }
    }
}