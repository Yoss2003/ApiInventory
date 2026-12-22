using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;

namespace InventoryAPI.Services;

public sealed class SunatSubmissionWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<SunatSubmissionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var processor = scope.ServiceProvider.GetRequiredService<SunatCpeProcessor>();
                var processed = await processor.ProcessNextAsync(stoppingToken);
                if (!processed) await Task.Delay(TimeSpan.FromSeconds(8), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error inesperado al procesar la cola de comprobantes SUNAT.");
                await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
            }
        }
    }
}

public sealed class SunatCpeProcessor(
    AppDbContext db,
    IPaymentCredentialProtector protector,
    ILogger<SunatCpeProcessor> logger)
{
    private const string ProviderCode = "SUNAT_CPE";
    private const string MerchantCode = "SUNAT";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly XNamespace Inv = "urn:oasis:names:specification:ubl:schema:xsd:Invoice-2";
    private static readonly XNamespace Summary = "urn:sunat:names:specification:ubl:peru:schema:xsd:SummaryDocuments-1";
    private static readonly XNamespace Cbc = "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2";
    private static readonly XNamespace Cac = "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2";
    private static readonly XNamespace Sac = "urn:sunat:names:specification:ubl:peru:schema:xsd:SunatAggregateComponents-1";
    private static readonly XNamespace Ext = "urn:oasis:names:specification:ubl:schema:xsd:CommonExtensionComponents-2";
    private static readonly XNamespace Ds = "http://www.w3.org/2000/09/xmldsig#";
    private static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/";
    private static readonly XNamespace Wsse = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd";

    private sealed record Credentials(string SolUser, string SolPassword, string CertificatePfxBase64, string CertificatePassword);
    private sealed record Claim(SunatElectronicDocument Document, CompanySunatSettings Settings, Company Company, Credentials Credentials);
    private sealed record CdrResult(string Code, string Message, string? ZipBase64);

    private static readonly string[] InvalidSummaryNamespaces =
    [
        "urn:oasis:names:specification:ubl:schema:xsd:SummaryDocuments-1",
        "urn:oasis:names:specification:ubl:schema:xsd:SummaryDocuments-2"
    ];

    public static bool IsLegacySummaryNamespaceRejection(string xml, string faultCode, string faultMessage) =>
        !string.IsNullOrWhiteSpace(xml) &&
        !string.IsNullOrWhiteSpace(faultCode) &&
        !string.IsNullOrWhiteSpace(faultMessage) &&
        faultCode.Contains("Client.0306", StringComparison.OrdinalIgnoreCase) &&
        faultMessage.Contains("unrecognized element", StringComparison.OrdinalIgnoreCase) &&
        InvalidSummaryNamespaces.Any(ns =>
            faultMessage.Contains("{" + ns + "}", StringComparison.OrdinalIgnoreCase) &&
            xml.Contains(ns, StringComparison.Ordinal));

    public async Task<(bool Success, string Message)> RecoverReceiptForResubmissionAsync(
        int companyId, int documentId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var document = await db.SunatElectronicDocuments
            .FromSqlInterpolated($"""
                SELECT * FROM "SunatElectronicDocuments"
                WHERE "Id" = {documentId} AND "CompanyId" = {companyId}
                FOR UPDATE
                """)
            .FirstOrDefaultAsync(ct);

        if (document is null)
            return (false, "No se encontró el comprobante en la empresa actual.");
        if (document.DocumentType != SunatCpeTypes.Receipt)
            return (false, "La recuperación controlada disponible actualmente solo admite boletas.");
        if (document.Status != SunatCpeStatuses.ReviewRequired)
            return (false, "El comprobante no está en estado ReviewRequired.");
        if (document.CdrZipBase64 is not null || document.ResponseCode is not null ||
            document.ResponseMessage is not null || document.SubmittedAtUtc is not null)
            return (false, "El comprobante tiene evidencia de respuesta o envío; requiere conciliación, no reenvío.");

        var summaryIds = await db.SunatDailySummaryDocuments
            .Where(link => link.CompanyId == companyId && link.ElectronicDocumentId == documentId)
            .Select(link => link.SummaryId)
            .Distinct()
            .ToArrayAsync(ct);
        if (summaryIds.Length != 1)
            return (false, "No existe un único resumen diario asociado; no se modificó el comprobante.");

        var summary = await db.SunatDailySummaries
            .FromSqlInterpolated($"""
                SELECT * FROM "SunatDailySummaries"
                WHERE "Id" = {summaryIds[0]} AND "CompanyId" = {companyId}
                FOR UPDATE
                """)
            .FirstOrDefaultAsync(ct);
        if (summary is null ||
            summary.Status is not (SunatCpeStatuses.ReviewRequired or SunatCpeStatuses.Processing) ||
            summary.Ticket is not null || summary.SubmittedAtUtc is not null ||
            summary.SignedXmlBase64 is not null || summary.CdrZipBase64 is not null)
            return (false, "El resumen no cumple los estados y evidencias requeridos para una recuperación segura; no se modificó.");

        // Both records are requeued together. The worker will rebuild and sign the
        // SummaryDocuments XML using the corrected contract, preserving the same
        // receipt ID, series, number, sale, snapshot, and summary sequence.
        document.Status = SunatCpeStatuses.Queued;
        document.LastError = null;
        document.NextAttemptAtUtc = null;
        summary.Status = SunatCpeStatuses.Queued;
        summary.LastError = null;
        summary.NextAttemptAtUtc = null;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return (true, $"La boleta {document.Series}-{document.Number} quedó en cola para regenerar el XML del mismo comprobante.");
    }

    public async Task<bool> ProcessNextAsync(CancellationToken ct)
    {
        var claim = await ClaimNextAsync(ct);
        if (claim is null) return false;

        try
        {
            if (claim.Document.DocumentType == SunatCpeTypes.Invoice)
                await ProcessInvoiceAsync(claim, ct);
            else
                await ProcessReceiptAsync(claim, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (SunatSubmissionOutcomeUnknownException ex)
        {
            logger.LogWarning(ex, "El resultado del envío SUNAT es incierto para {Series}-{Number}, empresa {CompanyId}. Se requiere revisión antes de reenviar.",
                claim.Document.Series, claim.Document.Number, claim.Document.CompanyId);
            await MarkReviewRequiredAsync(claim.Document.Id, ex.Message, ct);
        }
        catch (SunatDocumentValidationException ex)
        {
            logger.LogError(ex, "El XML de {Series}-{Number} no cumple el contrato UBL local. No se reintentará automáticamente.",
                claim.Document.Series, claim.Document.Number);
            await MarkReviewRequiredAsync(claim.Document.Id, ex.Message, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "No se pudo transmitir el comprobante {Series}-{Number} de la empresa {CompanyId}.",
                claim.Document.Series, claim.Document.Number, claim.Document.CompanyId);
            var hasSummaryTicket = claim.Document.DocumentType == SunatCpeTypes.Receipt &&
                await HasSummaryTicketAsync(claim.Document.Id, ct);
            if (claim.Document.SubmittedAtUtc is not null && !hasSummaryTicket)
                await MarkReviewRequiredAsync(claim.Document.Id,
                    "La comunicación con SUNAT comenzó, pero no existe una respuesta verificable. Se bloqueó el reenvío automático para evitar duplicados. " + ex.Message, ct);
            else
                await MarkRetryAsync(claim.Document.Id, ex.Message, ct);
        }

        return true;
    }

    private async Task<Claim?> ClaimNextAsync(CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var now = DateTime.UtcNow;

        // Processing is a lease, not a retryable queue state. If its lease expires,
        // the previous worker may have reached SUNAT before crashing. Never resend it
        // automatically: move it to manual review so the outcome can be reconciled.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "SunatElectronicDocuments"
            SET "Status" = 'ReviewRequired',
                "LastError" = 'El proceso SUNAT perdió su lease. El resultado del envío no puede asumirse; requiere conciliación antes de cualquier reenvío.',
                "NextAttemptAtUtc" = NULL
            WHERE "Status" = 'Processing'
              AND "NextAttemptAtUtc" IS NOT NULL
              AND "NextAttemptAtUtc" <= {now}
            """, ct);

        // Reconcile summaries whenever their linked receipt has been quarantined.
        // A ticket or submission marker is retained as evidence; it is never resent here.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "SunatDailySummaries" AS summary
            SET "Status" = 'ReviewRequired',
                "LastError" = CASE
                    WHEN summary."Ticket" IS NOT NULL OR summary."SubmittedAtUtc" IS NOT NULL
                    THEN 'El comprobante asociado requiere conciliación. Conserva el ticket y consulta su estado antes de cualquier reenvío.'
                    ELSE 'El comprobante asociado requiere revisión y el resumen no tiene ticket ni constancia de envío.'
                END,
                "NextAttemptAtUtc" = NULL
            WHERE summary."Status" = 'Processing'
              AND EXISTS (
                  SELECT 1
                  FROM "SunatDailySummaryDocuments" AS link
                  INNER JOIN "SunatElectronicDocuments" AS document
                    ON document."Id" = link."ElectronicDocumentId"
                  WHERE link."SummaryId" = summary."Id"
                    AND document."Status" = 'ReviewRequired'
              )
            """, ct);

        var document = await db.SunatElectronicDocuments
            .FromSqlInterpolated($"""
                SELECT * FROM "SunatElectronicDocuments"
                WHERE "Status" IN ('Queued','Retry')
                  AND ("NextAttemptAtUtc" IS NULL OR "NextAttemptAtUtc" <= {now})
                ORDER BY "CreatedAtUtc"
                LIMIT 1 FOR UPDATE SKIP LOCKED
                """)
            .FirstOrDefaultAsync(ct);
        if (document is null)
        {
            await tx.CommitAsync(ct);
            return null;
        }

        var settings = await db.CompanySunatSettings
            .FromSqlInterpolated($"""
                SELECT * FROM "CompanySunatSettings"
                WHERE "CompanyId" = {document.CompanyId}
                FOR UPDATE
                """)
            .FirstOrDefaultAsync(ct);
        if (settings is null || !settings.IsEnabled ||
            !protector.IsProtected(settings.ProtectedCredentials))
        {
            document.Status = SunatCpeStatuses.WaitingConfiguration;
            document.LastError = "Falta habilitar la configuración SUNAT de la empresa.";
            document.NextAttemptAtUtc = null;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return null;
        }

        if (document.Number == 0)
        {
            document.Series = document.DocumentType == SunatCpeTypes.Invoice
                ? settings.InvoiceSeries
                : settings.ReceiptSeries;
            if (document.DocumentType == SunatCpeTypes.Invoice)
            {
                document.Number = settings.NextInvoiceNumber;
                settings.NextInvoiceNumber++;
            }
            else
            {
                document.Number = settings.NextReceiptNumber;
                settings.NextReceiptNumber++;
            }
            if (document.Number <= 0 || document.Number > 99_999_999)
            {
                document.Status = SunatCpeStatuses.ReviewRequired;
                document.LastError = "El correlativo SUNAT superó el máximo permitido.";
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return null;
            }
        }

        var company = await db.Companies.AsNoTracking()
            .FirstAsync(x => x.Id == document.CompanyId, ct);
        var plaintext = protector.Unprotect(settings.ProtectedCredentials,
            new PaymentCredentialProtectionContext(document.CompanyId, ProviderCode, settings.Environment, MerchantCode));
        var credentials = JsonSerializer.Deserialize<Credentials>(plaintext, JsonOptions)
            ?? throw new InvalidOperationException("Las credenciales SUNAT guardadas no se pudieron leer.");

        document.Status = SunatCpeStatuses.Processing;
        document.AttemptCount++;
        document.LastError = null;
        document.NextAttemptAtUtc = now.AddMinutes(3);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new Claim(document, settings, company, credentials);
    }

    private async Task ProcessInvoiceAsync(Claim claim, CancellationToken ct)
    {
        var xml = claim.Document.SignedXmlBase64 is { Length: > 0 } saved
            ? Encoding.UTF8.GetString(Convert.FromBase64String(saved))
            : BuildSignedInvoice(claim);

        // A queued legacy payload may have been signed before the current SUNAT
        // contract was enforced. Never transmit a saved XML that lacks the new
        // operation-type or payment-term requirements.
        try
        {
            SunatInvoiceXmlContract.Validate(XDocument.Parse(xml, LoadOptions.PreserveWhitespace));
        }
        catch (Exception ex) when (ex is InvalidOperationException or XmlException or FormatException)
        {
            throw new SunatDocumentValidationException(
                "El XML guardado no cumple el contrato SUNAT vigente. Se requiere revisión; no se enviará ni reintentará automáticamente. " + ex.Message,
                ex);
        }

        claim.Document.SignedXmlBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(xml));
        await db.SaveChangesAsync(ct);

        try
        {
            var zip = MakeZip(FileStem(claim) + ".xml", Encoding.UTF8.GetBytes(xml));
            claim.Document.SubmittedAtUtc ??= DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            var response = await CallSunatAsync(claim.Settings, claim.Company.Ruc, claim.Credentials,
                "sendBill", new Dictionary<string, string>
                {
                    ["fileName"] = FileStem(claim) + ".ZIP",
                    ["contentFile"] = Convert.ToBase64String(zip)
                }, ct);
            var cdrBase64 = SoapValue(response, "applicationResponse", "document");
            if (string.IsNullOrWhiteSpace(cdrBase64))
                throw new SunatSoapException(Value(response, "faultstring") ?? "SUNAT respondió al envío sin adjuntar la CDR; el resultado debe verificarse antes de reenviar.");
            await ApplyCdrAsync(claim.Document.Id, cdrBase64, ct);
        }
        catch (SunatSoapFaultException ex)
        {
            await ApplySoapFaultAsync(claim.Document.Id, ex.Code, ex.Message, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or SunatSoapException or FormatException or InvalidDataException or XmlException ||
            ex is TaskCanceledException && !ct.IsCancellationRequested)
        {
            var recovered = await TryGetInvoiceCdrAsync(claim, ct);
            if (recovered is null)
                throw new SunatSubmissionOutcomeUnknownException(
                    $"SUNAT no confirmó el resultado del envío de {claim.Document.Series}-{claim.Document.Number}. Consulta su estado antes de cualquier reenvío.", ex);

            try
            {
                await ApplyCdrAsync(claim.Document.Id, recovered, ct);
            }
            catch (Exception recoveryException) when (recoveryException is not OperationCanceledException)
            {
                throw new SunatSubmissionOutcomeUnknownException(
                    $"SUNAT devolvió una CDR para {claim.Document.Series}-{claim.Document.Number}, pero OmniStock no pudo guardarla. No reenvíes el comprobante; requiere revisión.",
                    new AggregateException(ex, recoveryException));
            }
        }
    }

    private async Task ProcessReceiptAsync(Claim claim, CancellationToken ct)
    {
        var summary = await GetOrCreateSummaryAsync(claim, ct);
        var credentials = claim.Credentials;
        var cdrZip = (string?)null;
        string statusCode;
        string message;

        if (!string.IsNullOrWhiteSpace(summary.Ticket))
        {
            var status = await CallSunatAsync(claim.Settings, claim.Company.Ruc, credentials, "getStatus",
                new Dictionary<string, string> { ["ticket"] = summary.Ticket }, ct);
            statusCode = SoapValue(status, "statusCode") ?? "98";
            message = SoapValue(status, "statusMessage") ?? "SUNAT continúa procesando el resumen diario.";
            if (statusCode is "0" or "99")
                cdrZip = SoapValue(status, "content");
            else
            {
                await MarkSummaryRetryAsync(summary.Id, claim.Document.Id, message, ct);
                return;
            }
        }
        else
        {
            var xml = summary.SignedXmlBase64 is { Length: > 0 } saved
                ? Encoding.UTF8.GetString(Convert.FromBase64String(saved))
                : BuildSignedSummary(claim, summary);
            summary.SignedXmlBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(xml));
            summary.Status = SunatCpeStatuses.Processing;
            await db.SaveChangesAsync(ct);

            var fileName = SummaryStem(claim, summary);
            var zip = MakeZip(fileName + ".xml", Encoding.UTF8.GetBytes(xml));
            XDocument response;
            try
            {
                summary.SubmittedAtUtc ??= DateTime.UtcNow;
                claim.Document.SubmittedAtUtc ??= DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                response = await CallSunatAsync(claim.Settings, claim.Company.Ruc, credentials, "sendSummary",
                    new Dictionary<string, string>
                    {
                        ["fileName"] = fileName + ".ZIP",
                        ["contentFile"] = Convert.ToBase64String(zip)
                    }, ct);
            }
            catch (SunatSoapFaultException ex)
            {
                if (IsLegacySummaryNamespaceRejection(xml, ex.Code, ex.Message))
                {
                    // SUNAT explicitly rejected this exact legacy root element. No ticket
                    // was issued, so discard only this known-invalid signed payload and
                    // retry the same receipt with a newly generated UBL SummaryDocuments-1.
                    summary.SignedXmlBase64 = null;
                    var next = DateTime.UtcNow.AddSeconds(
                        Math.Min(300, Math.Pow(2, Math.Min(claim.Document.AttemptCount, 8)) * 5));
                    var exhausted = claim.Document.AttemptCount >= 12;
                    summary.Status = exhausted ? SunatCpeStatuses.ReviewRequired : SunatCpeStatuses.Retry;
                    summary.LastError = Limit(ex.Message, 2000);
                    summary.NextAttemptAtUtc = exhausted ? null : next;
                    claim.Document.Status = exhausted ? SunatCpeStatuses.ReviewRequired : SunatCpeStatuses.Retry;
                    claim.Document.LastError = Limit(ex.Message, 2000);
                    claim.Document.NextAttemptAtUtc = exhausted ? null : next;
                    await db.SaveChangesAsync(ct);
                    return;
                }

                await ApplyReceiptSoapFaultAsync(summary.Id, claim.Document.Id, ex.Code, ex.Message, ct);
                return;
            }
            summary.Ticket = SoapValue(response, "ticket");
            if (string.IsNullOrWhiteSpace(summary.Ticket))
                throw new InvalidOperationException(Value(response, "faultstring") ?? "SUNAT no devolvió el ticket del resumen diario.");
            summary.SubmittedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);

            var status = await CallSunatAsync(claim.Settings, claim.Company.Ruc, credentials, "getStatus",
                new Dictionary<string, string> { ["ticket"] = summary.Ticket }, ct);
            statusCode = SoapValue(status, "statusCode") ?? "98";
            message = SoapValue(status, "statusMessage") ?? "SUNAT continúa procesando el resumen diario.";
            if (statusCode is "0" or "99")
                cdrZip = SoapValue(status, "content");
            else
            {
                await MarkSummaryRetryAsync(summary.Id, claim.Document.Id, message, ct);
                return;
            }
        }

        if (string.IsNullOrWhiteSpace(cdrZip))
            throw new InvalidOperationException($"SUNAT terminó el resumen con estado {statusCode}, pero no adjuntó la CDR.");
        await ApplySummaryCdrAsync(summary.Id, claim.Document.Id, cdrZip, message, ct);
    }

    private async Task<SunatDailySummary> GetOrCreateSummaryAsync(Claim claim, CancellationToken ct)
    {
        var document = claim.Document;
        var existing = await (from link in db.SunatDailySummaryDocuments
                              join existingSummary in db.SunatDailySummaries on link.SummaryId equals existingSummary.Id
                              where link.ElectronicDocumentId == document.Id
                              select existingSummary).FirstOrDefaultAsync(ct);
        if (existing is not null) return existing;

        var snapshot = JsonDocument.Parse(document.SnapshotJson).RootElement;
        var date = DateOnly.Parse(snapshot.GetProperty("issueDate").GetString()!, CultureInfo.InvariantCulture);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var lockedSettings = await db.CompanySunatSettings
            .FromSqlInterpolated($"""
                SELECT * FROM "CompanySunatSettings"
                WHERE "CompanyId" = {document.CompanyId}
                FOR UPDATE
                """).FirstAsync(ct);
        var sequence = (await db.SunatDailySummaries
            .Where(x => x.CompanyId == document.CompanyId && x.ReferenceDate == date)
            .MaxAsync(x => (int?)x.SequenceNumber, ct) ?? 0) + 1;
        var summary = new SunatDailySummary
        {
            CompanyId = document.CompanyId,
            ReferenceDate = date,
            SequenceNumber = sequence,
            Status = SunatCpeStatuses.Processing,
            SnapshotJson = JsonSerializer.Serialize(new { documentId = document.Id, saleId = document.SaleId }),
            CreatedAtUtc = DateTime.UtcNow
        };
        db.SunatDailySummaries.Add(summary);
        await db.SaveChangesAsync(ct);
        db.SunatDailySummaryDocuments.Add(new SunatDailySummaryDocument
        {
            SummaryId = summary.Id,
            ElectronicDocumentId = document.Id,
            CompanyId = document.CompanyId
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return summary;
    }

    private string BuildSignedInvoice(Claim claim)
    {
        using var snapshot = JsonDocument.Parse(claim.Document.SnapshotJson);
        var root = snapshot.RootElement;
        var issuer = root.GetProperty("issuer");
        var buyer = root.GetProperty("buyer");
        var issueDate = root.GetProperty("issueDate").GetString()!;
        var issueTime = root.GetProperty("issueTime").GetString()!;
        var number = SunatInvoiceXmlContract.FormatDocumentNumber(claim.Document.Series, claim.Document.Number);
        var operationType = root.TryGetProperty("operationType", out var operationTypeElement)
            ? operationTypeElement.GetString() ?? "0101"
            : "0101";
        if (!root.TryGetProperty("paymentTerms", out var paymentTerms))
            throw new SunatDocumentValidationException(
                "La instantánea de la factura no contiene información de forma de pago. El comprobante requiere revisión y no será reenviado automáticamente.",
                new InvalidOperationException("Falta paymentTerms en SnapshotJson."));
        var baseAmount = root.GetProperty("taxableBase").GetDecimal();
        var igv = root.GetProperty("igvAmount").GetDecimal();
        var total = root.GetProperty("total").GetDecimal();
        var ruc = SunatIssuerValidator.ValidateAndNormalize(claim.Company.Ruc);
        XElement[] paymentTermsElements;
        try
        {
            paymentTermsElements = BuildInvoicePaymentTerms(paymentTerms);
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw new SunatDocumentValidationException(
                "La información de pago guardada no cumple las reglas de SUNAT. " + ex.Message,
                ex);
        }

        var businessName = issuer.GetProperty("businessName").GetString() ?? claim.Company.BusinessName;
        if (string.IsNullOrWhiteSpace(businessName))
            throw new InvalidOperationException("La razón social del emisor no está configurada.");
        var identityNumber = buyer.GetProperty("documentNumber").GetString() ?? string.Empty;
        var identityType = buyer.GetProperty("documentType").GetString() ?? "6";
        var buyerName = buyer.GetProperty("name").GetString() ?? string.Empty;
        if (identityType != "6" || identityNumber.Length != 11 || string.IsNullOrWhiteSpace(buyerName))
            throw new InvalidOperationException("La factura requiere RUC y razón social del comprador.");

        var invoice = new XElement(Inv + "Invoice",
            new XAttribute(XNamespace.Xmlns + "cac", Cac),
            new XAttribute(XNamespace.Xmlns + "cbc", Cbc),
            new XAttribute(XNamespace.Xmlns + "ext", Ext),
            new XAttribute(XNamespace.Xmlns + "ds", Ds),
            new XAttribute(XNamespace.Xmlns + "sac", Sac),
            new XElement(Ext + "UBLExtensions",
                new XElement(Ext + "UBLExtension", new XElement(Ext + "ExtensionContent"))),
            C("UBLVersionID", "2.1"),
            C("CustomizationID", "2.0"),
            new XElement(Cbc + "ProfileID",
                new XAttribute("schemeName", "SUNAT:Identificador de Tipo de Operación"),
                new XAttribute("schemeAgencyName", "PE:SUNAT"),
                new XAttribute("schemeURI", "urn:pe:gob:sunat:cpe:see:gem:catalogos:catalogo17"),
                "0101"),
            C("ID", number),
            C("IssueDate", issueDate),
            C("IssueTime", issueTime),
            new XElement(Cbc + "InvoiceTypeCode",
                new XAttribute("listID", operationType),
                new XAttribute("listAgencyName", "PE:SUNAT"),
                new XAttribute("listName", "SUNAT:Identificador de Tipo de Documento"),
                new XAttribute("listURI", "urn:pe:gob:sunat:cpe:see:gem:catalogos:catalogo01"),
                "01"),
            new XElement(Cbc + "DocumentCurrencyCode",
                new XAttribute("listID", "ISO 4217 Alpha"),
                new XAttribute("listName", "Currency"),
                new XAttribute("listAgencyName", "United Nations Economic Commission for Europe"),
                "PEN"),
            C("LineCountNumeric", root.GetProperty("items").GetArrayLength().ToString(CultureInfo.InvariantCulture)),
            new XElement(Cac + "Signature",
                C("ID", number),
                new XElement(Cac + "SignatoryParty",
                    new XElement(Cac + "PartyIdentification", C("ID", ruc)),
                    new XElement(Cac + "PartyName", C("Name", businessName))),
                new XElement(Cac + "DigitalSignatureAttachment",
                    new XElement(Cac + "ExternalReference", C("URI", "#signatureOmniStock")))),
            SupplierParty(ruc, businessName, claim.Settings),
            CustomerParty(identityType, identityNumber, buyerName, buyer.GetProperty("address").GetString(), claim.Settings),
            paymentTermsElements,
            BuildInvoiceTaxTotal(root.GetProperty("items"), igv),
            new XElement(Cac + "LegalMonetaryTotal",
                AmountElement("LineExtensionAmount", baseAmount),
                AmountElement("TaxExclusiveAmount", baseAmount),
                AmountElement("TaxInclusiveAmount", total),
                AmountElement("PayableAmount", total)),
            BuildInvoiceLines(root.GetProperty("items")));
        var unsignedDocument = new XDocument(new XDeclaration("1.0", "UTF-8", null), invoice);
        try
        {
            SunatInvoiceXmlContract.Validate(unsignedDocument);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or XmlException)
        {
            throw new SunatDocumentValidationException(ex.Message, ex);
        }
        return SignXml(unsignedDocument, claim.Credentials);
    }

    private string BuildSignedSummary(Claim claim, SunatDailySummary summary)
    {
        using var snapshot = JsonDocument.Parse(claim.Document.SnapshotJson);
        var root = snapshot.RootElement;
        var buyer = root.GetProperty("buyer");
        var issuerRuc = SunatIssuerValidator.ValidateAndNormalize(claim.Company.Ruc);
        var issueDate = DateOnly.Parse(root.GetProperty("issueDate").GetString()!, CultureInfo.InvariantCulture);
        var baseAmount = root.GetProperty("taxableBase").GetDecimal();
        var igv = root.GetProperty("igvAmount").GetDecimal();
        var total = root.GetProperty("total").GetDecimal();
        var number = $"{claim.Document.Series}-{claim.Document.Number}";
        var buyerType = buyer.GetProperty("documentType").GetString();
        var buyerNumber = buyer.GetProperty("documentNumber").GetString();
        if (string.IsNullOrWhiteSpace(buyerType)) buyerType = "0";
        if (string.IsNullOrWhiteSpace(buyerNumber)) buyerNumber = "0";

        var xml = new XElement(Summary + "SummaryDocuments",
            new XAttribute(XNamespace.Xmlns + "cac", Cac),
            new XAttribute(XNamespace.Xmlns + "cbc", Cbc),
            new XAttribute(XNamespace.Xmlns + "ext", Ext),
            new XAttribute(XNamespace.Xmlns + "sac", Sac),
            new XAttribute(XNamespace.Xmlns + "ds", Ds),
            new XElement(Ext + "UBLExtensions",
                new XElement(Ext + "UBLExtension", new XElement(Ext + "ExtensionContent"))),
            C("UBLVersionID", "2.0"),
            C("CustomizationID", "1.1"),
            C("ID", $"RC-{issueDate:yyyyMMdd}-{summary.SequenceNumber}"),
            C("ReferenceDate", issueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            C("IssueDate", DateTime.UtcNow.AddHours(-5).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            new XElement(Cac + "Signature",
                C("ID", "signatureOmniStock"),
                new XElement(Cac + "SignatoryParty",
                    new XElement(Cac + "PartyIdentification", C("ID", issuerRuc)),
                    new XElement(Cac + "PartyName", C("Name", claim.Company.BusinessName))),
                new XElement(Cac + "DigitalSignatureAttachment",
                    new XElement(Cac + "ExternalReference", C("URI", "#signatureOmniStock")))),
            new XElement(Cac + "AccountingSupplierParty",
                C("CustomerAssignedAccountID", issuerRuc),
                C("AdditionalAccountID", "6"),
                new XElement(Cac + "Party",
                    new XElement(Cac + "PartyLegalEntity", C("RegistrationName", claim.Company.BusinessName)))),
            new XElement(Sac + "SummaryDocumentsLine",
                C("LineID", "1"),
                C("DocumentTypeCode", "03"),
                C("ID", number),
                new XElement(Cac + "AccountingCustomerParty",
                    C("CustomerAssignedAccountID", buyerNumber),
                    C("AdditionalAccountID", buyerType)),
                new XElement(Cac + "Status", C("ConditionCode", "1")),
                AmountElement(Sac + "TotalAmount", total),
                new XElement(Sac + "BillingPayment",
                    AmountElement("PaidAmount", baseAmount),
                    C("InstructionID", "01")),
                new XElement(Cac + "TaxTotal",
                    AmountElement("TaxAmount", igv),
                    new XElement(Cac + "TaxSubtotal",
                        AmountElement("TaxAmount", igv),
                        TaxCategory()))));
        return SignXml(new XDocument(new XDeclaration("1.0", "UTF-8", null), xml), claim.Credentials);
    }

    private string SignXml(XDocument document, Credentials credentials)
    {
        var bytes = Convert.FromBase64String(credentials.CertificatePfxBase64);
        using var certificate = new X509Certificate2(bytes, credentials.CertificatePassword,
            X509KeyStorageFlags.EphemeralKeySet);
        using var rsa = certificate.GetRSAPrivateKey()
            ?? throw new InvalidOperationException("El certificado SUNAT no tiene una clave privada RSA.");
        var xml = new XmlDocument { PreserveWhitespace = true };
        using (var reader = document.CreateReader()) xml.Load(reader);
        var signed = new SignedXml(xml) { SigningKey = rsa };
        signed.SignedInfo!.CanonicalizationMethod = SignedXml.XmlDsigC14NTransformUrl;
        signed.SignedInfo.SignatureMethod = SignedXml.XmlDsigRSASHA1Url;
        var reference = new Reference { Uri = "", DigestMethod = SignedXml.XmlDsigSHA1Url };
        reference.AddTransform(new XmlDsigEnvelopedSignatureTransform());
        signed.AddReference(reference);
        var keyInfo = new KeyInfo();
        keyInfo.AddClause(new KeyInfoX509Data(certificate));
        signed.KeyInfo = keyInfo;
        signed.ComputeSignature();
        var signature = signed.GetXml();
        signature.SetAttribute("Id", "signatureOmniStock");
        var namespaceManager = new XmlNamespaceManager(xml.NameTable);
        namespaceManager.AddNamespace("ext", Ext.NamespaceName);
        var extensionContent = xml.SelectSingleNode("//ext:ExtensionContent", namespaceManager)
            ?? throw new InvalidOperationException("No se encontró el contenedor de firma UBL.");
        extensionContent.AppendChild(xml.ImportNode(signature, true));

        var signatureNode = xml.SelectSingleNode("//ds:Signature", CreateSignatureNamespaceManager(xml))
            as XmlElement ?? throw new InvalidOperationException("No se encontró la firma digital generada.");
        var verifier = new SignedXml(xml);
        verifier.LoadXml(signatureNode);
        if (!verifier.CheckSignature(certificate, true))
            throw new CryptographicException("La firma digital XMLDSig no superó la verificación criptográfica posterior a su generación.");

        var signedDocument = XDocument.Parse(xml.OuterXml, LoadOptions.PreserveWhitespace);
        try
        {
            SunatSignedDocumentContract.Validate(signedDocument);
        }
        catch (InvalidOperationException ex)
        {
            throw new SunatDocumentValidationException(ex.Message, ex);
        }
        return xml.OuterXml;
    }

    private async Task<XDocument> CallSunatAsync(
        CompanySunatSettings settings,
        string ruc,
        Credentials credentials,
        string method,
        IReadOnlyDictionary<string, string> parameters,
        CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        var endpoint = method == "getStatusCdr"
            ? "https://e-factura.sunat.gob.pe/ol-it-wsconscpegem/billConsultService"
            : settings.Environment == SunatEnvironments.Beta
                ? "https://e-beta.sunat.gob.pe/ol-ti-itcpfegem-beta/billService"
                : "https://e-factura.sunat.gob.pe/ol-ti-itcpfegem/billService";
        var user = settings.Environment == SunatEnvironments.Beta
            ? ruc + "MODDATOS"
            : ruc + credentials.SolUser;
        var password = settings.Environment == SunatEnvironments.Beta ? "MODDATOS" : credentials.SolPassword;

        var envelope = SunatSoapEnvelopeBuilder.Build(method, user, password, parameters);
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(new XDocument(envelope).ToString(SaveOptions.DisableFormatting), Encoding.UTF8, "text/xml")
        };
        request.Headers.TryAddWithoutValidation("SOAPAction", $"\"urn:{method}\"");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            try
            {
                var errorDocument = XDocument.Parse(body);
                var httpSoapFault = SunatSoapResponseReader.ReadFault(errorDocument);
                if (httpSoapFault is not null)
                {
                    logger.LogWarning(
                        "SUNAT SOAP {Method} devolvió SOAP Fault con HTTP no exitoso. HTTP {StatusCode}; endpoint {EndpointHost}; duración {ElapsedMs} ms; código {FaultCode}; detalle {FaultMessage}.",
                        method, (int)response.StatusCode, new Uri(endpoint).Host, stopwatch.ElapsedMilliseconds,
                        SanitizeDiagnostic(httpSoapFault.Code, 120), SanitizeDiagnostic(httpSoapFault.Message, 1200));
                    throw new SunatSoapFaultException(
                        SanitizeDiagnostic(httpSoapFault.Code, 120) ?? "SOAP_FAULT",
                        SanitizeDiagnostic(httpSoapFault.Message, 1200) ?? "SUNAT devolvió un rechazo SOAP sin descripción.");
                }
            }
            catch (XmlException)
            {
                // Preserve the HTTP failure when SUNAT did not return parseable XML.
            }

            throw CreateHttpFailure(response.StatusCode, body);
        }

        XDocument result;
        try
        {
            result = XDocument.Parse(body);
        }
        catch (XmlException ex)
        {
            throw new SunatSoapException($"SUNAT respondió HTTP {(int)response.StatusCode} con un cuerpo SOAP/XML inválido.", ex);
        }

        var fault = SunatSoapResponseReader.ReadFault(result);
        if (fault is not null)
        {
            logger.LogWarning(
                "SUNAT SOAP {Method} devolvió SOAP Fault. HTTP {StatusCode}; endpoint {EndpointHost}; duración {ElapsedMs} ms; código {FaultCode}; detalle {FaultMessage}.",
                method, (int)response.StatusCode, new Uri(endpoint).Host, stopwatch.ElapsedMilliseconds,
                SanitizeDiagnostic(fault.Code, 120), SanitizeDiagnostic(fault.Message, 1200));
            throw new SunatSoapFaultException(
                SanitizeDiagnostic(fault.Code, 120) ?? "SOAP_FAULT",
                SanitizeDiagnostic(fault.Message, 1200) ?? "SUNAT devolvió un rechazo SOAP sin descripción.");
        }
        logger.LogInformation(
            "SUNAT SOAP {Method} respondió. HTTP {StatusCode}; endpoint {EndpointHost}; Content-Type {ContentType}; duración {ElapsedMs} ms; elementos SOAP Body {BodyElements}.",
            method, (int)response.StatusCode, new Uri(endpoint).Host,
            response.Content.Headers.ContentType?.MediaType ?? "desconocido", stopwatch.ElapsedMilliseconds,
            string.Join(",", SunatSoapResponseReader.GetBodyElementNames(result)));
        return result;
    }

    private async Task<string?> TryGetInvoiceCdrAsync(Claim claim, CancellationToken ct)
    {
        if (claim.Settings.Environment == SunatEnvironments.Beta)
        {
            logger.LogWarning(
                "SUNAT Beta no publica el servicio de consulta getStatusCdr. No se puede recuperar la CDR de {Series}-{Number} desde este ambiente.",
                claim.Document.Series, claim.Document.Number);
            return null;
        }

        try
        {
            var result = await CallSunatAsync(claim.Settings, claim.Company.Ruc, claim.Credentials, "getStatusCdr",
                new Dictionary<string, string>
                {
                    ["rucComprobante"] = claim.Company.Ruc,
                    ["tipoComprobante"] = claim.Document.DocumentType,
                    ["serieComprobante"] = claim.Document.Series,
                    ["numeroComprobante"] = claim.Document.Number.ToString(CultureInfo.InvariantCulture)
                }, ct);
            return SoapValue(result, "content");
        }
        catch (Exception ex) when (ex is HttpRequestException or SunatSoapException or InvalidOperationException ||
            ex is TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex,
                "No se pudo consultar el estado/CDR en SUNAT para {Series}-{Number}, empresa {CompanyId}. No se asumirá que el comprobante fue rechazado ni se reenviará automáticamente.",
                claim.Document.Series, claim.Document.Number, claim.Document.CompanyId);
            return null;
        }
    }

    private async Task ApplySoapFaultAsync(int documentId, string code, string message, CancellationToken ct)
    {
        var document = await db.SunatElectronicDocuments.FirstAsync(x => x.Id == documentId, ct);
        document.Status = SunatCpeStatuses.Rejected;
        document.ResponseCode = code;
        document.ResponseMessage = message;
        document.SubmittedAtUtc ??= DateTime.UtcNow;
        document.NextAttemptAtUtc = null;
        document.LastError = null;
        await db.SaveChangesAsync(ct);
    }

    private async Task ApplyReceiptSoapFaultAsync(
        int summaryId, int documentId, string code, string message, CancellationToken ct)
    {
        var summary = await db.SunatDailySummaries.FirstAsync(x => x.Id == summaryId, ct);
        var document = await db.SunatElectronicDocuments.FirstAsync(x => x.Id == documentId, ct);
        summary.Status = SunatCpeStatuses.Rejected;
        summary.ResponseMessage = message;
        summary.LastError = null;
        summary.NextAttemptAtUtc = null;
        document.Status = SunatCpeStatuses.Rejected;
        document.ResponseCode = code;
        document.ResponseMessage = message;
        document.LastError = null;
        document.NextAttemptAtUtc = null;
        await db.SaveChangesAsync(ct);
    }

    private async Task ApplyCdrAsync(int documentId, string cdrBase64, CancellationToken ct)
    {
        var cdr = ReadCdr(Convert.FromBase64String(cdrBase64));
        var document = await db.SunatElectronicDocuments.FirstAsync(x => x.Id == documentId, ct);
        document.CdrZipBase64 = cdrBase64;
        document.SubmittedAtUtc ??= DateTime.UtcNow;
        document.ResponseCode = cdr.Code;
        document.ResponseMessage = cdr.Message;
        document.AcceptedAtUtc = cdr.Code == "0" ? DateTime.UtcNow : null;
        document.Status = cdr.Code == "0" ? SunatCpeStatuses.Accepted : SunatCpeStatuses.Rejected;
        document.NextAttemptAtUtc = null;
        document.LastError = cdr.Code == "0" ? null : cdr.Message;
        await db.SaveChangesAsync(ct);
    }

    private async Task ApplySummaryCdrAsync(int summaryId, int documentId, string cdrZip, string statusMessage, CancellationToken ct)
    {
        var cdr = ReadCdr(Convert.FromBase64String(cdrZip));
        var summary = await db.SunatDailySummaries.FirstAsync(x => x.Id == summaryId, ct);
        var document = await db.SunatElectronicDocuments.FirstAsync(x => x.Id == documentId, ct);
        summary.CdrZipBase64 = cdrZip;
        summary.ResponseMessage = statusMessage;
        summary.AcceptedAtUtc = cdr.Code == "0" ? DateTime.UtcNow : null;
        summary.Status = cdr.Code == "0" ? SunatCpeStatuses.Accepted : SunatCpeStatuses.Rejected;
        summary.NextAttemptAtUtc = null;
        summary.LastError = cdr.Code == "0" ? null : cdr.Message;
        document.CdrZipBase64 = cdrZip;
        document.ResponseCode = cdr.Code;
        document.ResponseMessage = cdr.Message;
        document.AcceptedAtUtc = cdr.Code == "0" ? DateTime.UtcNow : null;
        document.Status = cdr.Code == "0" ? SunatCpeStatuses.Accepted : SunatCpeStatuses.Rejected;
        document.NextAttemptAtUtc = null;
        document.LastError = cdr.Code == "0" ? null : cdr.Message;
        await db.SaveChangesAsync(ct);
    }

    private async Task MarkSummaryRetryAsync(int summaryId, int documentId, string message, CancellationToken ct)
    {
        var summary = await db.SunatDailySummaries.FirstAsync(x => x.Id == summaryId, ct);
        var document = await db.SunatElectronicDocuments.FirstAsync(x => x.Id == documentId, ct);
        var next = DateTime.UtcNow.AddSeconds(Math.Min(300, Math.Pow(2, Math.Min(document.AttemptCount, 8)) * 5));
        summary.Status = SunatCpeStatuses.Retry;
        summary.LastError = Limit(message, 2000);
        summary.NextAttemptAtUtc = next;
        document.Status = SunatCpeStatuses.Retry;
        document.LastError = Limit(message, 2000);
        document.NextAttemptAtUtc = next;
        await db.SaveChangesAsync(ct);
    }

    private async Task<bool> HasSummaryTicketAsync(int documentId, CancellationToken ct)
    {
        var summary = await (from link in db.SunatDailySummaryDocuments
                             join item in db.SunatDailySummaries on link.SummaryId equals item.Id
                             where link.ElectronicDocumentId == documentId
                             select item).FirstOrDefaultAsync(ct);
        return !string.IsNullOrWhiteSpace(summary?.Ticket);
    }

    private async Task MarkReviewRequiredAsync(int documentId, string message, CancellationToken ct)
    {
        var document = await db.SunatElectronicDocuments.FirstOrDefaultAsync(x => x.Id == documentId, ct);
        if (document is null) return;
        document.Status = SunatCpeStatuses.ReviewRequired;
        document.NextAttemptAtUtc = null;
        document.LastError = Limit(message, 2000);

        var linkedSummaryIds = await db.SunatDailySummaryDocuments
            .Where(link => link.ElectronicDocumentId == documentId)
            .Select(link => link.SummaryId)
            .Distinct()
            .ToArrayAsync(ct);
        if (linkedSummaryIds.Length > 0)
        {
            var summaries = await db.SunatDailySummaries
                .Where(summary => linkedSummaryIds.Contains(summary.Id))
                .ToListAsync(ct);
            foreach (var summary in summaries)
            {
                // A locally invalid receipt summary was never submitted. Keep its state
                // aligned with the receipt and require an explicit recovery decision.
                if (string.IsNullOrWhiteSpace(summary.Ticket))
                {
                    summary.Status = SunatCpeStatuses.ReviewRequired;
                    summary.NextAttemptAtUtc = null;
                    summary.LastError = Limit(message, 2000);
                }
            }
        }

        await db.SaveChangesAsync(ct);
    }

    private async Task MarkRetryAsync(int documentId, string message, CancellationToken ct)
    {
        var document = await db.SunatElectronicDocuments.FirstOrDefaultAsync(x => x.Id == documentId, ct);
        if (document is null) return;
        if (document.AttemptCount >= 12)
        {
            document.Status = SunatCpeStatuses.ReviewRequired;
            document.NextAttemptAtUtc = null;
        }
        else
        {
            document.Status = SunatCpeStatuses.Retry;
            var seconds = Math.Min(3600, Math.Pow(2, Math.Min(document.AttemptCount, 9)) * 5);
            document.NextAttemptAtUtc = DateTime.UtcNow.AddSeconds(seconds);
        }
        document.LastError = Limit(message, 2000);
        await db.SaveChangesAsync(ct);
    }

    private static CdrResult ReadCdr(byte[] zipBytes)
    {
        using var stream = new MemoryStream(zipBytes);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var entry = archive.Entries.FirstOrDefault(item => item.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("El archivo de respuesta de SUNAT no contiene XML CDR.");
        using var entryStream = entry.Open();
        var xml = XDocument.Load(entryStream);
        var code = Value(xml, "ResponseCode") ?? Value(xml, "statusCode") ?? "UNKNOWN";
        var message = Value(xml, "Description") ?? Value(xml, "statusMessage") ?? "SUNAT no informó una descripción.";
        return new CdrResult(code, message, Convert.ToBase64String(zipBytes));
    }

    private static XElement[] BuildInvoicePaymentTerms(JsonElement paymentTerms)
    {
        var type = paymentTerms.GetProperty("type").GetString();
        if (type == "Contado")
        {
            return
            [
                new XElement(Cac + "PaymentTerms",
                    C("ID", "FormaPago"),
                    C("PaymentMeansID", "Contado"))
            ];
        }

        if (type != "Credito")
            throw new InvalidOperationException("La forma de pago SUNAT debe ser Contado o Credito.");

        var pendingAmount = paymentTerms.GetProperty("netPendingAmount").GetDecimal();
        if (pendingAmount <= 0m)
            throw new InvalidOperationException("Una factura al crédito debe tener un monto neto pendiente mayor que cero.");

        var installments = paymentTerms.GetProperty("installments").EnumerateArray()
            .OrderBy(item => item.GetProperty("number").GetInt32())
            .ToArray();
        if (installments.Length == 0 || installments.Length > 999)
            throw new InvalidOperationException("La factura al crédito requiere entre una y 999 cuotas.");

        var terms = new List<XElement>
        {
            new(Cac + "PaymentTerms",
                C("ID", "FormaPago"),
                C("PaymentMeansID", "Credito"),
                AmountElement("Amount", pendingAmount))
        };

        var expectedNumber = 1;
        foreach (var installment in installments)
        {
            var number = installment.GetProperty("number").GetInt32();
            var amount = installment.GetProperty("amount").GetDecimal();
            var dueDate = installment.GetProperty("dueDate").GetString();
            if (number != expectedNumber++ || amount <= 0m ||
                !DateOnly.TryParseExact(dueDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                throw new InvalidOperationException("El cronograma SUNAT debe contener cuotas consecutivas, importes positivos y fechas válidas.");

            terms.Add(new XElement(Cac + "PaymentTerms",
                C("ID", "FormaPago"),
                C("PaymentMeansID", $"Cuota{number:D3}"),
                AmountElement("Amount", amount),
                C("PaymentDueDate", dueDate!)));
        }

        var installmentTotal = installments.Sum(item => item.GetProperty("amount").GetDecimal());
        if (decimal.Round(installmentTotal, 2, MidpointRounding.AwayFromZero) !=
            decimal.Round(pendingAmount, 2, MidpointRounding.AwayFromZero))
            throw new InvalidOperationException("La suma de las cuotas SUNAT debe coincidir con el monto neto pendiente de pago.");

        return terms.ToArray();
    }

    private static XElement SupplierParty(string ruc, string name, CompanySunatSettings settings) =>
        new(Cac + "AccountingSupplierParty",
            new XElement(Cac + "Party",
                new XElement(Cac + "PartyIdentification",
                    new XElement(Cbc + "ID",
                        new XAttribute("schemeID", "6"),
                        new XAttribute("schemeName", "SUNAT:Identificador de Documento de Identidad"),
                        new XAttribute("schemeAgencyName", "PE:SUNAT"),
                        new XAttribute("schemeURI", "urn:pe:gob:sunat:cpe:see:gem:catalogos:catalogo06"),
                        ruc)),
                new XElement(Cac + "PartyName", C("Name", name)),
                new XElement(Cac + "PartyTaxScheme",
                    C("RegistrationName", name),
                    SunatCompanyId(ruc, "6"),
                    new XElement(Cac + "RegistrationAddress",
                        C("ID", settings.Ubigeo),
                        C("AddressTypeCode", "0000"),
                        C("CityName", settings.Province),
                        C("CountrySubentity", settings.Department),
                        C("District", settings.District),
                        new XElement(Cac + "AddressLine", C("Line", settings.FiscalAddress)),
                        new XElement(Cac + "Country", C("IdentificationCode", "PE"))),
                    new XElement(Cac + "TaxScheme", C("ID", "-"))),
                new XElement(Cac + "PartyLegalEntity",
                    C("RegistrationName", name),
                    new XElement(Cac + "RegistrationAddress",
                        C("AddressTypeCode", "0000")))));

    private static XElement CustomerParty(string type, string number, string name, string? address, CompanySunatSettings settings) =>
        new(Cac + "AccountingCustomerParty",
            new XElement(Cac + "Party",
                new XElement(Cac + "PartyIdentification",
                    new XElement(Cbc + "ID",
                        new XAttribute("schemeID", type),
                        new XAttribute("schemeName", "SUNAT:Identificador de Documento de Identidad"),
                        new XAttribute("schemeAgencyName", "PE:SUNAT"),
                        new XAttribute("schemeURI", "urn:pe:gob:sunat:cpe:see:gem:catalogos:catalogo06"),
                        number)),
                new XElement(Cac + "PartyTaxScheme",
                    C("RegistrationName", name),
                    SunatCompanyId(number, type),
                    new XElement(Cac + "TaxScheme", C("ID", "-"))),
                new XElement(Cac + "PartyLegalEntity",
                    C("RegistrationName", name))));

    private static XElement SunatCompanyId(string number, string type) =>
        new(Cbc + "CompanyID",
            new XAttribute("schemeID", type),
            new XAttribute("schemeName", "SUNAT:Identificador de Documento de Identidad"),
            new XAttribute("schemeAgencyName", "PE:SUNAT"),
            new XAttribute("schemeURI", "urn:pe:gob:sunat:cpe:see:gem:catalogos:catalogo06"),
            number);

    private static XElement BuildInvoiceTaxTotal(JsonElement items, decimal totalTax)
    {
        var subtotals = items.EnumerateArray()
            .GroupBy(item => item.TryGetProperty("igvRate", out var rate) ? rate.GetDecimal() : 18m)
            .OrderBy(group => group.Key)
            .Select(group =>
            {
                var taxable = group.Sum(item => item.GetProperty("taxableBase").GetDecimal());
                var tax = group.Sum(item => item.GetProperty("igvAmount").GetDecimal());
                return new XElement(Cac + "TaxSubtotal",
                    AmountElement("TaxableAmount", taxable),
                    AmountElement("TaxAmount", tax),
                    TaxCategory(group.Key));
            }).ToArray();

        var calculatedTax = subtotals.Sum(item =>
            decimal.Parse(item.Element(Cbc + "TaxAmount")!.Value, CultureInfo.InvariantCulture));
        if (decimal.Round(calculatedTax, 2, MidpointRounding.AwayFromZero) !=
            decimal.Round(totalTax, 2, MidpointRounding.AwayFromZero))
            throw new InvalidOperationException("El IGV total de la factura no coincide con la suma del IGV de sus líneas.");

        return new XElement(Cac + "TaxTotal", AmountElement("TaxAmount", totalTax), subtotals);
    }

    private static IEnumerable<XElement> TaxCategory(decimal rate = 18m) =>
    [
        new XElement(Cac + "TaxCategory",
            new XElement(Cbc + "ID",
                new XAttribute("schemeID", "UN/ECE 5305"),
                new XAttribute("schemeName", "Tax Category Identifier"),
                new XAttribute("schemeAgencyName", "United Nations Economic Commission for Europe"),
                "S"),
            C("Percent", rate.ToString("0.00", CultureInfo.InvariantCulture)),
            new XElement(Cbc + "TaxExemptionReasonCode",
                new XAttribute("listAgencyName", "PE:SUNAT"),
                new XAttribute("listName", "SUNAT:Codigo de Tipo de Afectación del IGV"),
                new XAttribute("listURI", "urn:pe:gob:sunat:cpe:see:gem:catalogos:catalogo07"),
                "10"),
            new XElement(Cac + "TaxScheme",
                new XElement(Cbc + "ID",
                    new XAttribute("schemeID", "UN/ECE 5153"),
                    new XAttribute("schemeName", "Tax Scheme Identifier"),
                    new XAttribute("schemeAgencyName", "United Nations Economic Commission for Europe"),
                    "1000"),
                C("Name", "IGV"),
                C("TaxTypeCode", "VAT")))
    ];

    private static XElement[] BuildInvoiceLines(JsonElement items)
    {
        var lines = new List<XElement>();
        var number = 0;
        foreach (var item in items.EnumerateArray())
        {
            number++;
            var quantity = item.GetProperty("quantity").GetDecimal();
            var unitPrice = item.GetProperty("unitPriceBeforeTax").GetDecimal();
            var taxableBase = item.GetProperty("taxableBase").GetDecimal();
            var igv = item.GetProperty("igvAmount").GetDecimal();
            var igvRate = item.TryGetProperty("igvRate", out var rateElement) ? rateElement.GetDecimal() : 18m;
            if (igvRate < 0m || igvRate > 100m)
                throw new InvalidOperationException("La tasa de IGV de una línea está fuera del rango permitido.");
            var discount = decimal.Round(Math.Max(0m, quantity * unitPrice - taxableBase), 2, MidpointRounding.AwayFromZero);
            var description = item.GetProperty("description").GetString() ?? "Artículo";
            var code = item.GetProperty("code").GetString() ?? item.GetProperty("articleId").ToString();
            var unitCode = UnitCode(item.TryGetProperty("unit", out var unit) ? unit.GetString() : null);
            var line = new XElement(Cac + "InvoiceLine",
                C("ID", number.ToString(CultureInfo.InvariantCulture)),
                new XElement(Cbc + "InvoicedQuantity",
                    new XAttribute("unitCode", unitCode),
                    new XAttribute("unitCodeListID", "UN/ECE rec 20"),
                    new XAttribute("unitCodeListAgencyName", "United Nations Economic Commission for Europe"),
                    quantity.ToString("0.####", CultureInfo.InvariantCulture)),
                AmountElement("LineExtensionAmount", taxableBase),
                new XElement(Cac + "PricingReference",
                    new XElement(Cac + "AlternativeConditionPrice",
                        AmountElement("PriceAmount", unitPrice * (1m + igvRate / 100m)),
                        new XElement(Cbc + "PriceTypeCode",
                            new XAttribute("listName", "SUNAT:Indicador de Tipo de Precio"),
                            new XAttribute("listAgencyName", "PE:SUNAT"),
                            new XAttribute("listURI", "urn:pe:gob:sunat:cpe:see:gem:catalogos:catalogo16"),
                            "01"))),
                discount > 0 ? new XElement(Cac + "AllowanceCharge",
                    C("ChargeIndicator", "false"),
                    C("AllowanceChargeReasonCode", "00"),
                    C("AllowanceChargeReason", "Descuento comercial"),
                    NumericElement("MultiplierFactorNumeric", quantity * unitPrice == 0 ? 0 : discount / (quantity * unitPrice)),
                    AmountElement("Amount", discount),
                    AmountElement("BaseAmount", quantity * unitPrice)) : null,
                new XElement(Cac + "TaxTotal",
                    AmountElement("TaxAmount", igv),
                    new XElement(Cac + "TaxSubtotal",
                        AmountElement("TaxableAmount", taxableBase),
                        AmountElement("TaxAmount", igv),
                        TaxCategory(igvRate))),
                new XElement(Cac + "Item",
                    C("Description", description),
                    new XElement(Cac + "SellersItemIdentification", C("ID", code))),
                new XElement(Cac + "Price", AmountElement("PriceAmount", unitPrice)));
            lines.Add(line);
        }
        return lines.ToArray();
    }

    private static XElement C(string name, string value) => new(Cbc + name, value);
    private static XElement AmountElement(string name, decimal value) =>
        new(Cbc + name, new XAttribute("currencyID", "PEN"), F(value));
    private static XElement NumericElement(string name, decimal value) =>
        new(Cbc + name, value.ToString("0.000000", CultureInfo.InvariantCulture));
    private static XElement AmountElement(XName name, decimal value) =>
        new(name, new XAttribute("currencyID", "PEN"), F(value));
    private static string F(decimal value) => decimal.Round(value, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);
    private static string UnitCode(string? unit) => (unit ?? "").Trim().ToLowerInvariant() switch
    {
        "unidad" or "unidades" or "und" or "pieza" or "piezas" => "NIU",
        "kilogramo" or "kilogramos" or "kg" => "KGM",
        "gramo" or "gramos" or "g" => "GRM",
        "litro" or "litros" or "l" => "LTR",
        "metro" or "metros" or "m" => "MTR",
        "centímetro" or "centimetro" or "cm" => "CMT",
        "caja" or "cajas" => "BX",
        "par" or "pares" => "PR",
        "docena" or "docenas" => "DZN",
        _ => "NIU"
    };

    private static string FileStem(Claim claim) =>
        SunatInvoiceXmlContract.FormatInvoiceFileName(
            claim.Company.Ruc, claim.Document.DocumentType, claim.Document.Series, claim.Document.Number);
    private static string SummaryStem(Claim claim, SunatDailySummary summary) =>
        $"{claim.Company.Ruc}-RC-{summary.ReferenceDate:yyyyMMdd}-{summary.SequenceNumber}";

    private static byte[] MakeZip(string xmlName, byte[] xml)
    {
        if (string.IsNullOrWhiteSpace(xmlName) || Path.GetFileName(xmlName) != xmlName ||
            !xmlName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) || xml.Length == 0)
            throw new InvalidOperationException("El nombre o contenido XML del ZIP SUNAT no es válido.");

        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            var entry = archive.CreateEntry(xmlName, CompressionLevel.Optimal);
            using var content = entry.Open();
            content.Write(xml);
        }

        var zip = stream.ToArray();
        using var verificationStream = new MemoryStream(zip, writable: false);
        using var verificationArchive = new ZipArchive(verificationStream, ZipArchiveMode.Read);
        if (verificationArchive.Entries.Count != 1 ||
            !string.Equals(verificationArchive.Entries[0].FullName, xmlName, StringComparison.Ordinal))
            throw new InvalidDataException("El ZIP SUNAT debe contener exactamente el XML esperado.");

        using var entryStream = verificationArchive.Entries[0].Open();
        using var verifiedXml = new MemoryStream();
        entryStream.CopyTo(verifiedXml);
        var verifiedBytes = verifiedXml.ToArray();
        if (!xml.AsSpan().SequenceEqual(verifiedBytes))
            throw new InvalidDataException("El contenido XML del ZIP SUNAT no coincide con el XML firmado.");

        using var reader = XmlReader.Create(new MemoryStream(verifiedBytes),
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        while (reader.Read()) { }
        return zip;
    }

    private static XmlNamespaceManager CreateSignatureNamespaceManager(XmlDocument xml)
    {
        var manager = new XmlNamespaceManager(xml.NameTable);
        manager.AddNamespace("ds", Ds.NamespaceName);
        return manager;
    }

    private static string? SoapValue(XDocument xml, params string[] localNames) =>
        SunatSoapResponseReader.ReadValue(xml, localNames);

    private static string? Value(XDocument xml, string localName) =>
        xml.Descendants().FirstOrDefault(x => x.Name.LocalName == localName)?.Value;

    private static string Limit(string value, int length) =>
        value.Length <= length ? value : value[..length];

    private static HttpRequestException CreateHttpFailure(System.Net.HttpStatusCode statusCode, string body)
    {
        string? faultCode = null;
        string? faultMessage = null;
        try
        {
            var document = XDocument.Parse(body);
            var fault = document.Descendants().FirstOrDefault(element => element.Name.LocalName == "Fault");
            if (fault is not null)
            {
                faultCode = fault.Descendants().FirstOrDefault(element => element.Name.LocalName is "faultcode" or "Value")?.Value;
                faultMessage = fault.Descendants().FirstOrDefault(element => element.Name.LocalName is "faultstring" or "Text")?.Value;
            }
        }
        catch (XmlException)
        {
            // The HTTP status remains useful even when SUNAT returns a non-XML body.
        }

        var message = FormatSoapFailure((int)statusCode, faultCode, faultMessage);
        return new HttpRequestException(message, null, statusCode);
    }

    private static string FormatSoapFailure(int statusCode, string? faultCode, string? faultMessage)
    {
        var safeCode = SanitizeDiagnostic(faultCode, 120);
        var safeMessage = SanitizeDiagnostic(faultMessage, 1200);
        var details = string.Join(" | ", new[]
        {
            string.IsNullOrWhiteSpace(safeCode) ? null : $"SOAP fault: {safeCode}",
            string.IsNullOrWhiteSpace(safeMessage) ? null : safeMessage
        }.Where(value => value is not null));
        return string.IsNullOrWhiteSpace(details)
            ? $"SUNAT respondió HTTP {statusCode} sin un detalle SOAP legible."
            : $"SUNAT respondió HTTP {statusCode}. {details}";
    }

    private static string? SanitizeDiagnostic(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var sanitized = System.Text.RegularExpressions.Regex.Replace(value, @"[\r\n\t]+", " ").Trim();
        sanitized = System.Text.RegularExpressions.Regex.Replace(sanitized,
            @"(?i)(password|passwd|token|authorization)\s*[:=]\s*[^\s,;]+", "$1=[redacted]");
        return Limit(sanitized, maxLength);
    }

    private sealed class SunatSoapException(string message, Exception? innerException = null)
        : Exception(message, innerException);

    private sealed class SunatSoapFaultException(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }

    private sealed class SunatDocumentValidationException(string message, Exception innerException)
        : Exception(message, innerException);

    private sealed class SunatSubmissionOutcomeUnknownException(string message, Exception innerException)
        : Exception(message, innerException);
}