using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Models.DTO;
using InventoryAPI.Security;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Services;

public sealed record SunatCdrDownload(byte[] Content, string FileName);
public sealed record SunatXmlDownload(byte[] Content, string FileName);

public sealed class SunatBillingService(AppDbContext db, IPaymentCredentialProtector protector) : ISunatBillingService
{
    private const string ProviderCode = "SUNAT_CPE";
    private const string MerchantCode = "SUNAT";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<ServiceResult> GetConfigurationAsync(int companyId)
    {
        var settings = await db.CompanySunatSettings.AsNoTracking().FirstOrDefaultAsync(x => x.CompanyId == companyId);
        var issuerRuc = await db.Companies.AsNoTracking().Where(x => x.Id == companyId)
            .Select(x => x.Ruc).FirstOrDefaultAsync() ?? string.Empty;
        return ServiceResult.Ok(settings is null
            ? new SunatConfigurationResponse(issuerRuc, "Beta", "F001", "B001", 1, 1, "", "", "", "", "", 18m, false, false, false)
            : new SunatConfigurationResponse(issuerRuc, settings.Environment, settings.InvoiceSeries, settings.ReceiptSeries,
                settings.NextInvoiceNumber, settings.NextReceiptNumber, settings.FiscalAddress, settings.Ubigeo,
                settings.Department, settings.Province, settings.District, settings.IgvRate,
                protector.IsProtected(settings.ProtectedCredentials),
                IsConfigurationComplete(settings, issuerRuc, protector.IsProtected(settings.ProtectedCredentials)),
                settings.IsEnabled));
    }

    public async Task<ServiceResult> SaveConfigurationAsync(int companyId, SaveSunatConfigurationRequest request)
    {
        var company = await db.Companies.AsNoTracking().FirstOrDefaultAsync(x => x.Id == companyId && x.IsActive);
        if (company is null) return ServiceResult.NotFound("No se encontró una empresa activa.");
        if (company.Ruc.Length != 11 || company.Ruc.Any(ch => !char.IsDigit(ch)))
            return ServiceResult.BadRequest("La empresa debe tener un RUC válido de 11 dígitos.");

        var settings = await db.CompanySunatSettings.FirstOrDefaultAsync(x => x.CompanyId == companyId);
        if (settings is not null && !settings.Environment.Equals(request.Environment, StringComparison.Ordinal) &&
            await db.SunatElectronicDocuments.AnyAsync(x => x.CompanyId == companyId &&
                x.Status != SunatCpeStatuses.Accepted && x.Status != SunatCpeStatuses.Rejected &&
                x.Status != SunatCpeStatuses.ReviewRequired))
            return ServiceResult.Conflict("Resuelve los comprobantes pendientes antes de cambiar el ambiente SUNAT.");

        var hasExistingCredentials = settings is not null && protector.IsProtected(settings.ProtectedCredentials);
        var isConfigurationComplete = settings is not null &&
            IsConfigurationComplete(settings, company.Ruc, hasExistingCredentials);
        if (isConfigurationComplete)
        {
            var fiscalDataChanged =
                !string.Equals(settings!.InvoiceSeries, request.InvoiceSeries.Trim(), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(settings.ReceiptSeries, request.ReceiptSeries.Trim(), StringComparison.OrdinalIgnoreCase) ||
                settings.NextInvoiceNumber != request.NextInvoiceNumber ||
                settings.NextReceiptNumber != request.NextReceiptNumber ||
                !string.Equals(settings.FiscalAddress, request.FiscalAddress.Trim(), StringComparison.Ordinal) ||
                !string.Equals(settings.Ubigeo, request.Ubigeo.Trim(), StringComparison.Ordinal) ||
                !string.Equals(settings.Department, request.Department.Trim(), StringComparison.Ordinal) ||
                !string.Equals(settings.Province, request.Province.Trim(), StringComparison.Ordinal) ||
                !string.Equals(settings.District, request.District.Trim(), StringComparison.Ordinal);
            if (fiscalDataChanged)
                return ServiceResult.Conflict("La configuración fiscal ya está completada y sus datos están bloqueados. Solo puedes cambiar el ambiente y la emisión automática.");
        }

        var hasAnyNewCredential = !string.IsNullOrWhiteSpace(request.SolUser) || !string.IsNullOrWhiteSpace(request.SolPassword) ||
            !string.IsNullOrWhiteSpace(request.CertificatePfxBase64) || !string.IsNullOrWhiteSpace(request.CertificatePassword);
        var hasAllNewCredentials = !string.IsNullOrWhiteSpace(request.SolUser) && !string.IsNullOrWhiteSpace(request.SolPassword) &&
            !string.IsNullOrWhiteSpace(request.CertificatePfxBase64) && !string.IsNullOrWhiteSpace(request.CertificatePassword);
        if (isConfigurationComplete && hasAnyNewCredential)
            return ServiceResult.Conflict("Las credenciales SUNAT ya están protegidas y no pueden reemplazarse desde una configuración completada.");
        if (hasAnyNewCredential && !hasAllNewCredentials)
            return ServiceResult.BadRequest("Para cambiar credenciales, completa usuario SOL, clave SOL, certificado PFX y clave del certificado.");
        if (!hasExistingCredentials && !hasAllNewCredentials)
            return ServiceResult.BadRequest("Configura las credenciales SOL y el certificado digital antes de guardar.");

        string protectedCredentials;
        try
        {
            if (hasAllNewCredentials)
            {
                var certificateBytes = Convert.FromBase64String(request.CertificatePfxBase64!);
                if (certificateBytes.Length > 1_000_000)
                    return ServiceResult.BadRequest("El certificado supera el tamaño permitido de 1 MB.");
                using var certificate = new X509Certificate2(certificateBytes, request.CertificatePassword,
                    X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
                if (!certificate.HasPrivateKey)
                    return ServiceResult.BadRequest("El certificado digital no contiene una clave privada.");
                var plaintext = JsonSerializer.Serialize(new { solUser = request.SolUser!.Trim(), solPassword = request.SolPassword,
                    certificatePfxBase64 = request.CertificatePfxBase64, certificatePassword = request.CertificatePassword }, JsonOptions);
                protectedCredentials = protector.Protect(plaintext, new PaymentCredentialProtectionContext(companyId, ProviderCode, request.Environment, MerchantCode));
            }
            else
            {
                var oldEnvironment = settings!.Environment;
                var plaintext = protector.Unprotect(settings.ProtectedCredentials,
                    new PaymentCredentialProtectionContext(companyId, ProviderCode, oldEnvironment, MerchantCode));
                protectedCredentials = protector.Protect(plaintext,
                    new PaymentCredentialProtectionContext(companyId, ProviderCode, request.Environment, MerchantCode));
            }
        }
        catch (FormatException) { return ServiceResult.BadRequest("El certificado digital no está codificado correctamente."); }
        catch (CryptographicException) { return ServiceResult.BadRequest("No se pudo abrir el certificado. Revisa su clave."); }
        catch (PaymentCredentialProtectionException ex) { return ServiceResult.Conflict(ex.Message); }

        if (settings is null) { settings = new CompanySunatSettings { CompanyId = companyId }; db.CompanySunatSettings.Add(settings); }
        settings.Environment = request.Environment;
        settings.InvoiceSeries = request.InvoiceSeries.Trim().ToUpperInvariant();
        settings.ReceiptSeries = request.ReceiptSeries.Trim().ToUpperInvariant();
        settings.NextInvoiceNumber = request.NextInvoiceNumber;
        settings.NextReceiptNumber = request.NextReceiptNumber;
        settings.FiscalAddress = request.FiscalAddress.Trim(); settings.Ubigeo = request.Ubigeo.Trim();
        settings.Department = request.Department.Trim(); settings.Province = request.Province.Trim(); settings.District = request.District.Trim();
        settings.IgvRate = 18m; settings.ProtectedCredentials = protectedCredentials; settings.IsEnabled = request.IsEnabled;
        settings.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync();
        if (settings.IsEnabled)
            await db.SunatElectronicDocuments.Where(x => x.CompanyId == companyId && x.Status == SunatCpeStatuses.WaitingConfiguration)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, SunatCpeStatuses.Queued)
                    .SetProperty(x => x.LastError, (string?)null).SetProperty(x => x.NextAttemptAtUtc, (DateTime?)null));
        else
            await db.SunatElectronicDocuments.Where(x => x.CompanyId == companyId && x.Status == SunatCpeStatuses.Queued)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, SunatCpeStatuses.WaitingConfiguration)
                    .SetProperty(x => x.LastError, "La emisión SUNAT está deshabilitada.")
                    .SetProperty(x => x.NextAttemptAtUtc, (DateTime?)null));
        return ServiceResult.Ok(new SunatConfigurationResponse(company.Ruc, settings.Environment, settings.InvoiceSeries,
            settings.ReceiptSeries, settings.NextInvoiceNumber, settings.NextReceiptNumber, settings.FiscalAddress,
            settings.Ubigeo, settings.Department, settings.Province, settings.District, settings.IgvRate, true, true, settings.IsEnabled));
    }

    private static bool IsConfigurationComplete(CompanySunatSettings settings, string issuerRuc, bool hasCredentials) =>
        hasCredentials &&
        issuerRuc.Length == 11 && issuerRuc.All(char.IsDigit) &&
        !string.IsNullOrWhiteSpace(settings.FiscalAddress) &&
        System.Text.RegularExpressions.Regex.IsMatch(settings.Ubigeo, "^[0-9]{6}$") &&
        !string.IsNullOrWhiteSpace(settings.Department) &&
        !string.IsNullOrWhiteSpace(settings.Province) &&
        !string.IsNullOrWhiteSpace(settings.District) &&
        System.Text.RegularExpressions.Regex.IsMatch(settings.InvoiceSeries, "^(F|B)[0-9]{3}$") &&
        System.Text.RegularExpressions.Regex.IsMatch(settings.ReceiptSeries, "^(F|B)[0-9]{3}$");

    public async Task<ServiceResult> GetDocumentsAsync(
        int companyId,
        string? documentType,
        string? status,
        DateTime? createdFromUtc,
        DateTime? createdToUtc,
        DateTime? submittedFromUtc,
        DateTime? submittedToUtc)
    {
        var query = db.SunatElectronicDocuments.AsNoTracking().Where(x => x.CompanyId == companyId);

        if (!string.IsNullOrWhiteSpace(documentType))
        {
            var normalizedType = documentType.Trim();
            if (normalizedType is not (SunatCpeTypes.Invoice or SunatCpeTypes.Receipt))
                return ServiceResult.BadRequest("El tipo de documento debe ser 01 (factura) o 03 (boleta).");
            query = query.Where(x => x.DocumentType == normalizedType);
        }

        if (!string.IsNullOrWhiteSpace(status))
            query = query.Where(x => x.Status == status.Trim());
        if (createdFromUtc.HasValue)
            query = query.Where(x => x.CreatedAtUtc >= createdFromUtc.Value);
        if (createdToUtc.HasValue)
            query = query.Where(x => x.CreatedAtUtc < createdToUtc.Value);
        if (submittedFromUtc.HasValue)
            query = query.Where(x => x.SubmittedAtUtc >= submittedFromUtc.Value);
        if (submittedToUtc.HasValue)
            query = query.Where(x => x.SubmittedAtUtc < submittedToUtc.Value);

        var documents = await query.OrderByDescending(x => x.CreatedAtUtc).Select(x => new
        {
            x.Id, x.SaleId, x.DocumentType, x.Series, x.Number, x.Status, x.ResponseCode, x.ResponseMessage,
            x.LastError, x.AttemptCount, x.CreatedAtUtc, x.SubmittedAtUtc, x.AcceptedAtUtc,
            HasCdr = !string.IsNullOrEmpty(x.CdrZipBase64),
            HasSignedXml = x.DocumentType == SunatCpeTypes.Invoice
                ? !string.IsNullOrEmpty(x.SignedXmlBase64)
                : db.SunatDailySummaryDocuments.Any(link => link.ElectronicDocumentId == x.Id && link.CompanyId == companyId &&
                    db.SunatDailySummaries.Any(summary => summary.Id == link.SummaryId && summary.CompanyId == companyId &&
                        !string.IsNullOrEmpty(summary.SignedXmlBase64)))
        }).ToListAsync();
        return ServiceResult.Ok(documents);
    }

    public async Task<ServiceResult> DownloadXmlAsync(int companyId, int documentId)
    {
        var document = await db.SunatElectronicDocuments.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == documentId && x.CompanyId == companyId);
        if (document is null) return ServiceResult.NotFound();

        string? xmlBase64 = document.DocumentType == SunatCpeTypes.Invoice
            ? document.SignedXmlBase64
            : await (from link in db.SunatDailySummaryDocuments.AsNoTracking()
                     join summary in db.SunatDailySummaries.AsNoTracking() on link.SummaryId equals summary.Id
                     where link.ElectronicDocumentId == documentId && link.CompanyId == companyId &&
                           summary.CompanyId == companyId && summary.SignedXmlBase64 != null
                     orderby summary.CreatedAtUtc descending
                     select summary.SignedXmlBase64).FirstOrDefaultAsync();

        if (string.IsNullOrWhiteSpace(xmlBase64))
            return ServiceResult.Conflict("OmniStock todavía no tiene un XML firmado disponible para este comprobante.");

        try
        {
            var bytes = Convert.FromBase64String(xmlBase64);
            return ServiceResult.Ok(new SunatXmlDownload(bytes,
                $"{document.DocumentType}-{document.Series}-{document.Number:D8}.xml"));
        }
        catch (FormatException)
        {
            return ServiceResult.Conflict("El XML firmado almacenado no tiene un formato válido. Se requiere revisión técnica.");
        }
    }

    public async Task<ServiceResult> DownloadCdrAsync(int companyId, int documentId)
    {
        var document = await db.SunatElectronicDocuments.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == documentId && x.CompanyId == companyId);
        if (document is null) return ServiceResult.NotFound();
        if (string.IsNullOrWhiteSpace(document.CdrZipBase64))
            return ServiceResult.Conflict("SUNAT aún no ha devuelto una constancia para este comprobante.");
        return ServiceResult.Ok(new SunatCdrDownload(Convert.FromBase64String(document.CdrZipBase64),
            $"{document.DocumentType}-{document.Series}-{document.Number}.zip"));
    }
}
