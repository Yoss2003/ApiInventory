using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Models.DTO;
using InventoryAPI.Repositories;
using InventoryAPI.Repositories.IRepositories;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace InventoryAPI.Services
{
    // DNI y RUC utilizan la misma configuración central de Decolecta.
    // Nunca se devuelve el token o la respuesta cruda de errores del proveedor.
    public sealed class CustomerService(
        IWorkFlow workFlow, HttpClient httpClient, IDecolectaTokenProvider decolectaTokens)
        : WorkContainer<Customer>(workFlow), ICustomerService
    {
        private static CustomerReadDto ToReadDto(Customer c) => new(
            c.Id,
            c.DocumentNumber,
            c.Name,
            c.Phone,
            c.Email,
            c.Address,
            CustomerTypeCatalog.Normalize(c.Segment),
            c.CommercialNotes,
            c.RegistrationDate,
            c.IsActive,
            c.CompanyId,
            c.Initial);

        public async Task<List<CustomerReadDto>> GetCustomersByCompanyAsync(int companyId)
        {
            var customers = await _workFlow.Repository<Customer>()
                .Query(asNoTracking: true)
                .Where(c => c.CompanyId == companyId && c.IsActive)
                .ToListAsync();

            return [.. customers.Select(ToReadDto)];
        }

        public async Task<CustomerReadDto?> GetCustomerByIdAsync(int id, int companyId)
        {
            var customer = await _workFlow.Repository<Customer>()
                .Query(asNoTracking: true)
                .FirstOrDefaultAsync(c => c.Id == id && c.CompanyId == companyId && c.IsActive);

            return customer is null ? null : ToReadDto(customer);
        }

        public async Task<ServiceResult> CreateCustomerAsync(CustomerWriteDto dto, int companyId)
        {
            if (!CustomerTypeCatalog.IsValid(dto.CustomerType))
                return ServiceResult.BadRequest("Selecciona un tipo de cliente válido.");

            var customer = new Customer
            {
                DocumentNumber = dto.DocumentNumber?.Trim(),
                Name = dto.Name.Trim(),
                Phone = dto.Phone?.Trim(),
                Email = dto.Email?.Trim(),
                Address = dto.Address?.Trim(),
                Segment = CustomerTypeCatalog.Normalize(dto.CustomerType),
                CommercialNotes = dto.CommercialNotes?.Trim(),
                RegistrationDate = dto.RegistrationDate?.Trim(),
                CompanyId = companyId,
                IsActive = true
            };

            if (!await CreateAsync(customer))
                return ServiceResult.BadRequest("No se pudo crear el cliente.");

            return ServiceResult.Created(ToReadDto(customer));
        }

        public async Task<ServiceResult> UpdateCustomerAsync(int id, CustomerWriteDto dto, int companyId)
        {
            if (!CustomerTypeCatalog.IsValid(dto.CustomerType))
                return ServiceResult.BadRequest("Selecciona un tipo de cliente válido.");

            var existing = await _workFlow.Repository<Customer>()
                .Query(asNoTracking: false)
                .FirstOrDefaultAsync(c => c.Id == id && c.CompanyId == companyId && c.IsActive);

            if (existing is null) return ServiceResult.NotFound();

            existing.DocumentNumber = dto.DocumentNumber?.Trim();
            existing.Name = dto.Name.Trim();
            existing.Phone = dto.Phone?.Trim();
            existing.Email = dto.Email?.Trim();
            existing.Address = dto.Address?.Trim();
            existing.Segment = CustomerTypeCatalog.Normalize(dto.CustomerType);
            existing.CommercialNotes = dto.CommercialNotes?.Trim();
            existing.RegistrationDate = dto.RegistrationDate?.Trim();

            _workFlow.Repository<Customer>().Update(existing);
            await _workFlow.CompleteAsync();
            return ServiceResult.NoContent();
        }

        public async Task<ServiceResult> DeleteCustomerAsync(int id, int companyId)
        {
            var existing = await _workFlow.Repository<Customer>()
                .Query(asNoTracking: false)
                .FirstOrDefaultAsync(c => c.Id == id && c.CompanyId == companyId && c.IsActive);

            if (existing is null) return ServiceResult.NotFound();

            existing.IsActive = false;
            _workFlow.Repository<Customer>().Update(existing);
            await _workFlow.CompleteAsync();
            return ServiceResult.NoContent();
        }

        public async Task<(bool IsSuccess, string DataOrError)> ConsultarDniExternoAsync(string dni)
        {
            if (!Regex.IsMatch(dni ?? string.Empty, @"^[0-9]{8}$"))
                return (false, "El DNI debe tener exactamente 8 dígitos numéricos.");

            // La misma prioridad y el mismo ámbito de administración central
            // que se utilizan en SupplierService para consultar RUC.
            var token = await decolectaTokens.GetDocumentTokenAsync();
            if (string.IsNullOrWhiteSpace(token))
                return (false, "El servicio de DNI no está configurado. Configura el token maestro de Decolecta.");

            try
            {
                using var request = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"https://api.decolecta.com/v1/reniec/dni?numero={dni}");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                using var response = await httpClient.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead);

                if (!response.IsSuccessStatusCode)
                {
                    var message = response.StatusCode switch
                    {
                        HttpStatusCode.Unauthorized =>
                            "Decolecta rechazó la clave de acceso para consultar DNI (401).",
                        HttpStatusCode.Forbidden =>
                            "La clave no tiene acceso a consultas DNI (403). Revisa el plan RENIEC en Decolecta.",
                        HttpStatusCode.NotFound =>
                            "No se encontraron datos para el DNI consultado (404).",
                        HttpStatusCode.TooManyRequests =>
                            "Se alcanzó el límite de consultas DNI de Decolecta (429).",
                        _ =>
                            $"Decolecta no pudo responder la consulta DNI (HTTP {(int)response.StatusCode})."
                    };
                    return (false, message);
                }

                using var document = JsonDocument.Parse(
                    await response.Content.ReadAsStringAsync());
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    return (false, "La consulta DNI devolvió un formato inesperado.");

                // Compatibilidad con respuestas envueltas y respuestas planas.
                if (root.TryGetProperty("data", out var data) &&
                    data.ValueKind == JsonValueKind.Object)
                    root = data;

                static string Field(JsonElement obj, string name)
                {
                    return obj.TryGetProperty(name, out var prop) &&
                        prop.ValueKind == JsonValueKind.String
                        ? prop.GetString()?.Trim() ?? string.Empty : string.Empty;
                }

                var firstName = Field(root, "first_name");
                var firstLastName = Field(root, "first_last_name");
                var secondLastName = Field(root, "second_last_name");
                var returnedDocument = Field(root, "document_number");
                if (!string.IsNullOrWhiteSpace(returnedDocument) &&
                    !string.Equals(dni, returnedDocument, StringComparison.Ordinal))
                    return (false, "El servicio devolvió datos de un DNI diferente. No se usarán.");
                if (string.IsNullOrWhiteSpace(firstName))
                    return (false, "No se obtuvo un nombre válido para el DNI consultado.");

                // Sólo proyectar los campos necesarios para autocompletar el formulario.
                var result = JsonSerializer.Serialize(new
                {
                    first_name = firstName,
                    first_last_name = firstLastName,
                    second_last_name = secondLastName,
                    full_name = string.Join(" ", new[]
                        { firstName, firstLastName, secondLastName }
                        .Where(value => !string.IsNullOrWhiteSpace(value))),
                    document_number = dni
                });
                return (true, result);
            }
            catch (JsonException)
            {
                return (false, "La consulta DNI devolvió datos que no se pudieron interpretar.");
            }
            catch (TaskCanceledException)
            {
                return (false, "La consulta DNI agotó el tiempo de respuesta. Intenta nuevamente.");
            }
            catch (HttpRequestException)
            {
                return (false, "No se pudo conectar con Decolecta para consultar DNI.");
            }
        }
    }
}
