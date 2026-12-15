using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Models.DTO;
using InventoryAPI.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Controllers;

[Route("api/SunatBilling")]
public sealed class SunatBillingController(
    AppDbContext db,
    InventoryAccessPolicy access,
    IPaymentCredentialProtector protector) : BaseApiController
{
    private const string ProviderCode = "SUNAT_CPE";
    private const string MerchantCode = "SUNAT";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [HttpGet("configuration")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetConfiguration()
    {
        if (!await access.HasAsync(User, InventoryPermissionCodes.ManageMaster)) return Forbid();
        var companyId = ObtenerEmpresaSegura();
        if (companyId <= 0) return Unauthorized();

        var settings = await db.CompanySunatSettings.AsNoTracking()
            .FirstOrDefaultAsync(x => x.CompanyId == companyId);
        var issuerRuc = await db.Companies.AsNoTracking()
            .Where(x => x.Id == companyId)
            .Select(x => x.Ruc)
            .FirstOrDefaultAsync() ?? string.Empty;
        return Ok(settings is null
            ? new SunatConfigurationResponse(issuerRuc, "Beta", "F001", "B001", 1, 1, "", "", "", "", "", 18m, false, false)
            : new SunatConfigurationResponse(
                issuerRuc, settings.Environment, settings.InvoiceSeries, settings.ReceiptSeries,
                settings.NextInvoiceNumber, settings.NextReceiptNumber,
                settings.FiscalAddress, settings.Ubigeo, settings.Department, settings.Province,
                settings.District, settings.IgvRate,
                protector.IsProtected(settings.ProtectedCredentials), settings.IsEnabled));
    }

    [HttpPut("configuration")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> SaveConfiguration([FromBody] SaveSunatConfigurationRequest request)
    {
        if (!await access.HasAsync(User, InventoryPermissionCodes.ManageMaster)) return Forbid();
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var companyId = ObtenerEmpresaSegura();
        if (companyId <= 0) return Unauthorized();

        var company = await db.Companies.AsNoTracking().FirstOrDefaultAsync(x => x.Id == companyId && x.IsActive);
        if (company is null) return NotFound("No se encontró una empresa activa.");
        if (company.Ruc.Length != 11 || company.Ruc.Any(ch => !char.IsDigit(ch)))
            return BadRequest(new { error = "La empresa debe tener un RUC válido de 11 dígitos." });

        var settings = await db.CompanySunatSettings.FirstOrDefaultAsync(x => x.CompanyId == companyId);
        if (settings is not null &&
            !settings.Environment.Equals(request.Environment, StringComparison.Ordinal) &&
            await db.SunatElectronicDocuments.AnyAsync(x => x.CompanyId == companyId &&
                x.Status != SunatCpeStatuses.Accepted &&
                x.Status != SunatCpeStatuses.Rejected &&
                x.Status != SunatCpeStatuses.ReviewRequired))
            return Conflict(new { error = "Resuelve los comprobantes pendientes antes de cambiar el ambiente SUNAT." });
        var hasExistingCredentials = settings is not null && protector.IsProtected(settings.ProtectedCredentials);
        var hasAnyNewCredential = !string.IsNullOrWhiteSpace(request.SolUser) ||
            !string.IsNullOrWhiteSpace(request.SolPassword) ||
            !string.IsNullOrWhiteSpace(request.CertificatePfxBase64) ||
            !string.IsNullOrWhiteSpace(request.CertificatePassword);
        var hasAllNewCredentials = !string.IsNullOrWhiteSpace(request.SolUser) &&
            !string.IsNullOrWhiteSpace(request.SolPassword) &&
            !string.IsNullOrWhiteSpace(request.CertificatePfxBase64) &&
            !string.IsNullOrWhiteSpace(request.CertificatePassword);

        if (hasAnyNewCredential && !hasAllNewCredentials)
            return BadRequest(new { error = "Para cambiar credenciales, completa usuario SOL, clave SOL, certificado PFX y clave del certificado." });
        if (!hasExistingCredentials && !hasAllNewCredentials)
            return BadRequest(new { error = "Configura las credenciales SOL y el certificado digital antes de guardar." });

        string protectedCredentials;
        try
        {
            if (hasAllNewCredentials)
            {
                var certificateBytes = Convert.FromBase64String(request.CertificatePfxBase64!);
                if (certificateBytes.Length > 1_000_000)
                    return BadRequest(new { error = "El certificado supera el tamaño permitido de 1 MB." });
                using var certificate = new X509Certificate2(
                    certificateBytes, request.CertificatePassword,
                    X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
                if (!certificate.HasPrivateKey)
                    return BadRequest(new { error = "El certificado digital no contiene una clave privada." });

                var plaintext = JsonSerializer.Serialize(new
                {
                    solUser = request.SolUser!.Trim(),
                    solPassword = request.SolPassword,
                    certificatePfxBase64 = request.CertificatePfxBase64,
                    certificatePassword = request.CertificatePassword
                }, JsonOptions);
                protectedCredentials = protector.Protect(plaintext, new PaymentCredentialProtectionContext(
                    companyId, ProviderCode, request.Environment, MerchantCode));
            }
            else
            {
                var oldEnvironment = settings!.Environment;
                var plaintext = protector.Unprotect(settings.ProtectedCredentials,
                    new PaymentCredentialProtectionContext(companyId, ProviderCode, oldEnvironment, MerchantCode));
                protectedCredentials = protector.Protect(plaintext, new PaymentCredentialProtectionContext(
                    companyId, ProviderCode, request.Environment, MerchantCode));
            }
        }
        catch (FormatException)
        {
            return BadRequest(new { error = "El certificado digital no está codificado correctamente." });
        }
        catch (CryptographicException)
        {
            return BadRequest(new { error = "No se pudo abrir el certificado. Revisa su clave." });
        }
        catch (PaymentCredentialProtectionException ex)
        {
            return Conflict(new { error = ex.Message });
        }

        if (settings is null)
        {
            settings = new CompanySunatSettings { CompanyId = companyId };
            db.CompanySunatSettings.Add(settings);
        }

        settings.Environment = request.Environment;
        settings.InvoiceSeries = request.InvoiceSeries.Trim().ToUpperInvariant();
        settings.ReceiptSeries = request.ReceiptSeries.Trim().ToUpperInvariant();
        settings.NextInvoiceNumber = request.NextInvoiceNumber;
        settings.NextReceiptNumber = request.NextReceiptNumber;
        settings.FiscalAddress = request.FiscalAddress.Trim();
        settings.Ubigeo = request.Ubigeo.Trim();
        settings.Department = request.Department.Trim();
        settings.Province = request.Province.Trim();
        settings.District = request.District.Trim();
        settings.IgvRate = 18m;
        settings.ProtectedCredentials = protectedCredentials;
        settings.IsEnabled = request.IsEnabled;
        settings.UpdatedAtUtc = DateTime.UtcNow;

        await db.SaveChangesAsync();
        if (settings.IsEnabled)
        {
            await db.SunatElectronicDocuments
                .Where(x => x.CompanyId == companyId && x.Status == SunatCpeStatuses.WaitingConfiguration)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.Status, SunatCpeStatuses.Queued)
                    .SetProperty(x => x.LastError, (string?)null)
                    .SetProperty(x => x.NextAttemptAtUtc, (DateTime?)null));
        }
        else
        {
            await db.SunatElectronicDocuments
                .Where(x => x.CompanyId == companyId && x.Status == SunatCpeStatuses.Queued)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.Status, SunatCpeStatuses.WaitingConfiguration)
                    .SetProperty(x => x.LastError, "La emisión SUNAT está deshabilitada.")
                    .SetProperty(x => x.NextAttemptAtUtc, (DateTime?)null));
        }
        return Ok(new SunatConfigurationResponse(
            company.Ruc, settings.Environment, settings.InvoiceSeries, settings.ReceiptSeries,
            settings.NextInvoiceNumber, settings.NextReceiptNumber,
            settings.FiscalAddress, settings.Ubigeo, settings.Department, settings.Province,
            settings.District, settings.IgvRate, true, settings.IsEnabled));
    }

    [HttpGet("documents")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetDocuments()
    {
        if (!await access.HasAsync(User, InventoryPermissionCodes.ManageMaster)) return Forbid();
        var companyId = ObtenerEmpresaSegura();
        if (companyId <= 0) return Unauthorized();

        var documents = await db.SunatElectronicDocuments.AsNoTracking()
            .Where(x => x.CompanyId == companyId)
            .OrderByDescending(x => x.CreatedAtUtc)
            .Take(100)
            .Select(x => new
            {
                x.Id, x.SaleId, x.DocumentType, x.Series, x.Number, x.Status,
                x.ResponseCode, x.ResponseMessage, x.LastError,
                x.AttemptCount, x.CreatedAtUtc, x.SubmittedAtUtc, x.AcceptedAtUtc,
                HasCdr = !string.IsNullOrEmpty(x.CdrZipBase64)
            })
            .ToListAsync();
        return Ok(documents);
    }
    [HttpGet("documents/{id:int}/cdr")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> DownloadCdr(int id)
    {
        if (!await access.HasAsync(User, InventoryPermissionCodes.ManageMaster)) return Forbid();
        var companyId = ObtenerEmpresaSegura();
        if (companyId <= 0) return Unauthorized();

        var document = await db.SunatElectronicDocuments.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id && x.CompanyId == companyId);
        if (document is null) return NotFound();
        if (string.IsNullOrWhiteSpace(document.CdrZipBase64))
            return Conflict(new { error = "SUNAT aún no ha devuelto una constancia para este comprobante." });

        var content = Convert.FromBase64String(document.CdrZipBase64);
        var fileName = $"{document.DocumentType}-{document.Series}-{document.Number}.zip";
        return File(content, "application/zip", fileName);
    }

}
