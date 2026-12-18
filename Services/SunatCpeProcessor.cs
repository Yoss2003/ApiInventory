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
    private static readonly XNamespace Summary = "urn:oasis:names:specification:ubl:schema:xsd:SummaryDocuments-2";
    private static readonly XNamespace Cbc = "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2";
    private static readonly XNamespace Cac = "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2";
    private static readonly XNamespace Sac = "urn:sunat:names:specification:ubl:peru:schema:xsd:SunatAggregateComponents-1";
    private static readonly XNamespace Ext = "urn:oasis:names:specification:ubl:schema:xsd:CommonExtensionComponents-2";
    private static readonly XNamespace Ds = "http://www.w3.org/2000/09/xmldsig#";
    private static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/";
    private static readonly XNamespace Service = "http://service.sunat.gob.pe";
    private static readonly XNamespace Wsse = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd";

    private sealed record Credentials(string SolUser, string SolPassword, string CertificatePfxBase64, string CertificatePassword);
    private sealed record Claim(SunatElectronicDocument Document, CompanySunatSettings Settings, Company Company, Credentials Credentials);
    private sealed record CdrResult(string Code, string Message, string? ZipBase64);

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
        catch (Exception ex)
        {
            logger.LogWarning(ex, "No se pudo transmitir el comprobante {Series}-{Number} de la empresa {CompanyId}.",
                claim.Document.Series, claim.Document.Number, claim.Document.CompanyId);
            await MarkRetryAsync(claim.Document.Id, ex.Message, ct);
        }

        return true;
    }

    private async Task<Claim?> ClaimNextAsync(CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var now = DateTime.UtcNow;
        var document = await db.SunatElectronicDocuments
            .FromSqlInterpolated($"""
                SELECT * FROM "SunatElectronicDocuments"
                WHERE "Status" IN ('Queued','Retry','Processing')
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
        claim.Document.SignedXmlBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(xml));
        await db.SaveChangesAsync(ct);

        try
        {
            var zip = MakeZip(FileStem(claim) + ".xml", Encoding.UTF8.GetBytes(xml));
            var response = await CallSunatAsync(claim.Settings, claim.Company.Ruc, claim.Credentials,
                "sendBill", new Dictionary<string, string>
                {
                    ["fileName"] = FileStem(claim) + ".zip",
                    ["contentFile"] = Convert.ToBase64String(zip)
                }, ct);
            var cdrBase64 = Value(response, "document");
            if (string.IsNullOrWhiteSpace(cdrBase64))
                throw new InvalidOperationException(Value(response, "faultstring") ?? "SUNAT no devolvió la CDR de la factura.");
            await ApplyCdrAsync(claim.Document.Id, cdrBase64, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or SunatSoapException)
        {
            var recovered = await TryGetInvoiceCdrAsync(claim, ct);
            if (recovered is not null)
                await ApplyCdrAsync(claim.Document.Id, recovered, ct);
            else
                throw new SunatSubmissionOutcomeUnknownException(
                    $"SUNAT no confirmó el resultado del envío de {claim.Document.Series}-{claim.Document.Number}. Consulta su estado antes de cualquier reenvío.", ex);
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
            statusCode = Value(status, "statusCode") ?? "98";
            message = Value(status, "statusMessage") ?? "SUNAT continúa procesando el resumen diario.";
            if (statusCode is "0" or "99")
                cdrZip = Value(status, "content");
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
            var response = await CallSunatAsync(claim.Settings, claim.Company.Ruc, credentials, "sendSummary",
                new Dictionary<string, string>
                {
                    ["fileName"] = fileName + ".zip",
                    ["contentFile"] = Convert.ToBase64String(zip)
                }, ct);
            summary.Ticket = Value(response, "ticket");
            if (string.IsNullOrWhiteSpace(summary.Ticket))
                throw new InvalidOperationException(Value(response, "faultstring") ?? "SUNAT no devolvió el ticket del resumen diario.");
            summary.SubmittedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);

            var status = await CallSunatAsync(claim.Settings, claim.Company.Ruc, credentials, "getStatus",
                new Dictionary<string, string> { ["ticket"] = summary.Ticket }, ct);
            statusCode = Value(status, "statusCode") ?? "98";
            message = Value(status, "statusMessage") ?? "SUNAT continúa procesando el resumen diario.";
            if (statusCode is "0" or "99")
                cdrZip = Value(status, "content");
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
        var number = $"{claim.Document.Series}-{claim.Document.Number}";
        var baseAmount = root.GetProperty("taxableBase").GetDecimal();
        var igv = root.GetProperty("igvAmount").GetDecimal();
        var total = root.GetProperty("total").GetDecimal();
        var ruc = SunatIssuerValidator.ValidateAndNormalize(claim.Company.Ruc);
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
            C("ID", number),
            C("IssueDate", issueDate),
            C("IssueTime", issueTime),
            new XElement(Cbc + "InvoiceTypeCode",
                new XAttribute("listAgencyName", "PE:SUNAT"),
                new XAttribute("listName", "Tipo de Documento"),
                new XAttribute("listURI", "urn:pe:gob:sunat:cpe:see:gem:catalogos:catalogo01"),
                new XAttribute("listID", "0101"), "01"),
            C("DocumentCurrencyCode", "PEN"),
            new XElement(Cac + "Signature",
                C("ID", number),
                new XElement(Cac + "SignatoryParty",
                    new XElement(Cac + "PartyIdentification", C("ID", ruc)),
                    new XElement(Cac + "PartyName", C("Name", businessName))),
                new XElement(Cac + "DigitalSignatureAttachment",
                    new XElement(Cac + "ExternalReference", C("URI", "#signatureOmniStock")))),
            SupplierParty(ruc, businessName, claim.Settings),
            CustomerParty(identityType, identityNumber, buyerName, buyer.GetProperty("address").GetString(), claim.Settings),
            new XElement(Cac + "TaxTotal",
                AmountElement("TaxAmount", igv),
                new XElement(Cac + "TaxSubtotal",
                    AmountElement("TaxableAmount", baseAmount),
                    AmountElement("TaxAmount", igv),
                    TaxCategory())),
            new XElement(Cac + "LegalMonetaryTotal",
                AmountElement("LineExtensionAmount", baseAmount),
                AmountElement("TaxExclusiveAmount", baseAmount),
                AmountElement("TaxInclusiveAmount", total),
                AmountElement("PayableAmount", total)),
            BuildInvoiceLines(root.GetProperty("items")));
        return SignXml(new XDocument(new XDeclaration("1.0", "UTF-8", null), invoice), claim.Credentials);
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
            X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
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
        var endpoint = method == "getStatusCdr"
            ? "https://e-factura.sunat.gob.pe/ol-it-wsconscpegem/billConsultService"
            : settings.Environment == SunatEnvironments.Beta
                ? "https://e-beta.sunat.gob.pe/ol-ti-itcpfegem-beta/billService"
                : "https://e-factura.sunat.gob.pe/ol-ti-itcpfegem/billService";
        var user = settings.Environment == SunatEnvironments.Beta
            ? ruc + "MODDATOS"
            : ruc + credentials.SolUser;
        var password = settings.Environment == SunatEnvironments.Beta ? "MODDATOS" : credentials.SolPassword;

        var envelope = new XElement(Soap + "Envelope",
            new XAttribute(XNamespace.Xmlns + "ser", Service),
            new XAttribute(XNamespace.Xmlns + "wsse", Wsse),
            new XElement(Soap + "Header",
                new XElement(Wsse + "Security",
                    new XElement(Wsse + "UsernameToken",
                        new XElement(Wsse + "Username", user),
                        new XElement(Wsse + "Password", password)))),
            new XElement(Soap + "Body",
                new XElement(Service + method,
                    parameters.Select(parameter => new XElement(Service + parameter.Key, parameter.Value)))));
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(new XDocument(envelope).ToString(SaveOptions.DisableFormatting), Encoding.UTF8, "text/xml")
        };
        request.Headers.TryAddWithoutValidation("SOAPAction", $"\"urn:{method}\"");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw CreateHttpFailure(response.StatusCode, body);

        XDocument result;
        try
        {
            result = XDocument.Parse(body);
        }
        catch (XmlException ex)
        {
            throw new SunatSoapException($"SUNAT respondió HTTP {(int)response.StatusCode} con un cuerpo SOAP/XML inválido.", ex);
        }

        var fault = result.Descendants().FirstOrDefault(element => element.Name.LocalName == "Fault");
        if (fault is not null)
        {
            var code = fault.Descendants().FirstOrDefault(element => element.Name.LocalName is "faultcode" or "Value")?.Value;
            var message = fault.Descendants().FirstOrDefault(element => element.Name.LocalName is "faultstring" or "Text")?.Value;
            throw new SunatSoapException(FormatSoapFailure((int)response.StatusCode, code, message));
        }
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
            return Value(result, "content");
        }
        catch (Exception ex) when (ex is HttpRequestException or SunatSoapException or InvalidOperationException)
        {
            logger.LogWarning(ex,
                "No se pudo consultar el estado/CDR en SUNAT para {Series}-{Number}, empresa {CompanyId}. No se asumirá que el comprobante fue rechazado ni se reenviará automáticamente.",
                claim.Document.Series, claim.Document.Number, claim.Document.CompanyId);
            return null;
        }
    }

    private async Task ApplyCdrAsync(int documentId, string cdrBase64, CancellationToken ct)
    {
        var cdr = ReadCdr(Convert.FromBase64String(cdrBase64));
        var document = await db.SunatElectronicDocuments.FirstAsync(x => x.Id == documentId, ct);
        document.CdrZipBase64 = cdrBase64;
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

    private async Task MarkReviewRequiredAsync(int documentId, string message, CancellationToken ct)
    {
        var document = await db.SunatElectronicDocuments.FirstOrDefaultAsync(x => x.Id == documentId, ct);
        if (document is null) return;
        document.Status = SunatCpeStatuses.ReviewRequired;
        document.NextAttemptAtUtc = null;
        document.LastError = Limit(message, 2000);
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

    private static XElement SupplierParty(string ruc, string name, CompanySunatSettings settings) =>
        new(Cac + "AccountingSupplierParty",
            new XElement(Cac + "Party",
                new XElement(Cac + "PartyIdentification",
                    new XElement(Cbc + "ID", new XAttribute("schemeID", "6"), ruc)),
                new XElement(Cac + "PartyName", C("Name", name)),
                new XElement(Cac + "PartyLegalEntity",
                    C("RegistrationName", name),
                    new XElement(Cac + "RegistrationAddress",
                        C("AddressTypeCode", "0000"),
                        C("ID", settings.Ubigeo),
                        C("CityName", settings.Province),
                        C("CountrySubentity", settings.Department),
                        C("District", settings.District),
                        new XElement(Cac + "AddressLine", C("Line", settings.FiscalAddress)),
                        new XElement(Cac + "Country", C("IdentificationCode", "PE"))))));

    private static XElement CustomerParty(string type, string number, string name, string? address, CompanySunatSettings settings) =>
        new(Cac + "AccountingCustomerParty",
            new XElement(Cac + "Party",
                new XElement(Cac + "PartyIdentification",
                    new XElement(Cbc + "ID", new XAttribute("schemeID", type), number)),
                new XElement(Cac + "PartyLegalEntity",
                    C("RegistrationName", name),
                    !string.IsNullOrWhiteSpace(address)
                        ? new XElement(Cac + "RegistrationAddress",
                            new XElement(Cac + "AddressLine", C("Line", address)),
                            new XElement(Cac + "Country", C("IdentificationCode", "PE")))
                        : null)));

    private static IEnumerable<XElement> TaxCategory() =>
    [
        new XElement(Cac + "TaxCategory",
            C("ID", "S"),
            C("Percent", "18.00"),
            C("TaxExemptionReasonCode", "10"),
            new XElement(Cac + "TaxScheme",
                C("ID", "1000"),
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
            var discount = decimal.Round(Math.Max(0m, quantity * unitPrice - taxableBase), 2, MidpointRounding.AwayFromZero);
            var description = item.GetProperty("description").GetString() ?? "Artículo";
            var code = item.GetProperty("code").GetString() ?? item.GetProperty("articleId").ToString();
            var unitCode = UnitCode(item.TryGetProperty("unit", out var unit) ? unit.GetString() : null);
            var line = new XElement(Cac + "InvoiceLine",
                C("ID", number.ToString(CultureInfo.InvariantCulture)),
                new XElement(Cbc + "InvoicedQuantity", new XAttribute("unitCode", unitCode),
                    quantity.ToString("0.####", CultureInfo.InvariantCulture)),
                AmountElement("LineExtensionAmount", taxableBase),
                discount > 0 ? new XElement(Cac + "AllowanceCharge",
                    C("ChargeIndicator", "false"),
                    C("AllowanceChargeReasonCode", "00"),
                    C("AllowanceChargeReason", "Descuento comercial"),
                    NumericElement("MultiplierFactorNumeric", quantity * unitPrice == 0 ? 0 : discount / (quantity * unitPrice)),
                    AmountElement("Amount", discount),
                    AmountElement("BaseAmount", quantity * unitPrice)) : null,
                new XElement(Cac + "PricingReference",
                    new XElement(Cac + "AlternativeConditionPrice",
                        AmountElement("PriceAmount", unitPrice * 1.18m),
                        C("PriceTypeCode", "01"))),
                new XElement(Cac + "TaxTotal",
                    AmountElement("TaxAmount", igv),
                    new XElement(Cac + "TaxSubtotal",
                        AmountElement("TaxableAmount", taxableBase),
                        AmountElement("TaxAmount", igv),
                        TaxCategory())),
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
        $"{claim.Company.Ruc}-{claim.Document.DocumentType}-{claim.Document.Series}-{claim.Document.Number}";
    private static string SummaryStem(Claim claim, SunatDailySummary summary) =>
        $"{claim.Company.Ruc}-RC-{summary.ReferenceDate:yyyyMMdd}-{summary.SequenceNumber}";

    private static byte[] MakeZip(string xmlName, byte[] xml)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            var entry = archive.CreateEntry(xmlName, CompressionLevel.Optimal);
            using var content = entry.Open();
            content.Write(xml);
        }
        return stream.ToArray();
    }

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

    private sealed class SunatSubmissionOutcomeUnknownException(string message, Exception innerException)
        : Exception(message, innerException);
}