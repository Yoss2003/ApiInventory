using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using System.Xml.Schema;
using UblSharp.Validation;

namespace InventoryAPI.Services;

/// <summary>Validates SUNAT-specific invoice rules and the normative OASIS UBL 2.1 XSD.</summary>
public static class SunatInvoiceXmlContract
{
    private static readonly XNamespace Invoice = "urn:oasis:names:specification:ubl:schema:xsd:Invoice-2";
    private static readonly XNamespace Cbc = "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2";
    private static readonly XNamespace Cac = "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2";
    private static readonly UblDocumentValidator Validator = new();

    public static string FormatDocumentNumber(string? series, int number)
    {
        var normalizedSeries = series?.Trim().ToUpperInvariant();
        if (normalizedSeries is null || !Regex.IsMatch(normalizedSeries, "^[A-Z][0-9]{3}$", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("La serie de factura SUNAT debe tener el formato F###.");
        if (number is < 1 or > 99_999_999)
            throw new InvalidOperationException("El correlativo de factura SUNAT debe estar entre 1 y 99,999,999.");

        return $"{normalizedSeries}-{number.ToString("D8", CultureInfo.InvariantCulture)}";
    }

    public static string FormatInvoiceFileName(string issuerRuc, string documentType, string? series, int number)
    {
        if (string.IsNullOrWhiteSpace(issuerRuc) || issuerRuc.Length != 11 ||
            issuerRuc.Any(character => character is < '0' or > '9'))
            throw new InvalidOperationException("El RUC del emisor debe contener once dígitos.");
        if (documentType is not ("01" or "03"))
            throw new InvalidOperationException("El tipo de comprobante SUNAT no es válido.");

        return $"{issuerRuc}-{documentType}-{FormatDocumentNumber(series, number)}";
    }

    public static void Validate(XDocument document)
    {
        var root = document.Root;
        if (root?.Name != Invoice + "Invoice")
            throw new InvalidOperationException("El documento SUNAT debe tener una raíz UBL Invoice 2.1.");

        RequireValue(root, Cbc + "UBLVersionID", "2.1");
        RequireValue(root, Cbc + "CustomizationID", "2.0");
        var profile = RequireElement(root, Cbc + "ProfileID");
        RequireValue(root, Cbc + "ProfileID", "0101");
        RequireAttribute(profile, "schemeName", "SUNAT:Identificador de Tipo de Operación");
        RequireAttribute(profile, "schemeAgencyName", "PE:SUNAT");
        RequireAttribute(profile, "schemeURI", "urn:pe:gob:sunat:cpe:see:gem:catalogos:catalogo17");

        var id = RequireElement(root, Cbc + "ID").Value;
        if (!Regex.IsMatch(id, "^[A-Z][0-9]{3}-[0-9]{8}$", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("El identificador de factura debe usar serie y correlativo de ocho dígitos.");

        var invoiceType = RequireElement(root, Cbc + "InvoiceTypeCode");
        if (invoiceType.Value != "01")
            throw new InvalidOperationException("El tipo de comprobante de una factura debe ser 01.");
        RequireAttribute(invoiceType, "listID", "0101");
        RequireAttribute(invoiceType, "listAgencyName", "PE:SUNAT");
        RequireAttribute(invoiceType, "listName", "SUNAT:Identificador de Tipo de Documento");
        RequireAttribute(invoiceType, "listURI", "urn:pe:gob:sunat:cpe:see:gem:catalogos:catalogo01");

        RequireValue(root, Cbc + "DocumentCurrencyCode", "PEN");
        // Validate the legal registration name before the annex address so the
        // contract reports the most actionable missing issuer field first.
        ValidateIssuerPartyLegalEntity(root);
        ValidatePartyTaxScheme(root, Cac + "AccountingSupplierParty", true);
        ValidateIssuerPartyIdentification(root);
        ValidateCustomerPartyIdentification(root);
        ValidateCustomerPartyLegalEntity(root);
        ValidatePartyTaxScheme(root, Cac + "AccountingCustomerParty", false);

        var lineCount = int.Parse(RequireElement(root, Cbc + "LineCountNumeric").Value, CultureInfo.InvariantCulture);
        var lines = root.Elements(Cac + "InvoiceLine").ToArray();
        if (lineCount <= 0 || lineCount != lines.Length)
            throw new InvalidOperationException("LineCountNumeric debe coincidir con la cantidad de InvoiceLine.");

        var monetaryTotal = RequireElement(root, Cac + "LegalMonetaryTotal");
        var lineTotal = ReadAmount(monetaryTotal, "LineExtensionAmount");
        var exclusiveTotal = ReadAmount(monetaryTotal, "TaxExclusiveAmount");
        var inclusiveTotal = ReadAmount(monetaryTotal, "TaxInclusiveAmount");
        var payableTotal = ReadAmount(monetaryTotal, "PayableAmount");
        var lineSum = lines.Sum(line => ReadAmount(line, "LineExtensionAmount"));
        if (lineSum != lineTotal || lineTotal != exclusiveTotal || inclusiveTotal != payableTotal)
            throw new InvalidOperationException("Los importes de las líneas y los totales monetarios de la factura no coinciden.");

        var issueDateText = RequireElement(root, Cbc + "IssueDate").Value;
        if (!DateOnly.TryParseExact(issueDateText, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var issueDate))
            throw new InvalidOperationException("IssueDate debe tener el formato SUNAT yyyy-MM-dd.");
        ValidatePaymentTerms(root, inclusiveTotal, issueDate);

        var taxTotal = RequireElement(root, Cac + "TaxTotal");
        var taxAmount = ReadAmount(taxTotal, "TaxAmount");
        var taxSubtotals = taxTotal.Elements(Cac + "TaxSubtotal").ToArray();
        if (taxSubtotals.Length != 1 ||
            taxSubtotals.Sum(subtotal => ReadAmount(subtotal, "TaxAmount")) != taxAmount ||
            taxSubtotals.Sum(subtotal => ReadAmount(subtotal, "TaxableAmount")) != exclusiveTotal ||
            inclusiveTotal != exclusiveTotal + taxAmount)
            throw new InvalidOperationException("El IGV desglosado no coincide con el total de la factura.");

        foreach (var taxCategory in root.Descendants(Cac + "TaxCategory"))
        {
            var categoryId = RequireElement(taxCategory, Cbc + "ID");
            RequireAttribute(categoryId, "schemeID", "UN/ECE 5305");
            RequireAttribute(categoryId, "schemeName", "Tax Category Identifier");
            RequireAttribute(categoryId, "schemeAgencyName", "United Nations Economic Commission for Europe");
            if (categoryId.Value != "S")
                throw new InvalidOperationException("El código de categoría tributaria IGV debe ser S.");

            var percent = decimal.Parse(RequireElement(taxCategory, Cbc + "Percent").Value,
                NumberStyles.Number, CultureInfo.InvariantCulture);
            if (percent != 18m)
                throw new InvalidOperationException("La factura estándar OmniStock solo admite IGV gravado a la tasa vigente del 18 %.");

            var exemption = RequireElement(taxCategory, Cbc + "TaxExemptionReasonCode");
            RequireAttribute(exemption, "listAgencyName", "PE:SUNAT");
            RequireAttribute(exemption, "listName", "SUNAT:Codigo de Tipo de Afectación del IGV");
            RequireAttribute(exemption, "listURI", "urn:pe:gob:sunat:cpe:see:gem:catalogos:catalogo07");
            if (exemption.Value != "10")
                throw new InvalidOperationException("La factura estándar gravada debe utilizar el código de afectación IGV 10.");

            var taxScheme = taxCategory.Element(Cac + "TaxScheme")
                ?? throw new InvalidOperationException("Falta TaxScheme en la categoría IGV.");
            if (taxScheme.Element(Cbc + "Name")?.Value != "IGV" ||
                taxScheme.Element(Cbc + "TaxTypeCode")?.Value != "VAT")
                throw new InvalidOperationException("La categoría tributaria debe identificar el tributo IGV (VAT).");

            var taxSchemeId = taxScheme.Element(Cbc + "ID")
                ?? throw new InvalidOperationException("Falta el identificador del esquema IGV.");
            RequireAttribute(taxSchemeId, "schemeID", "UN/ECE 5153");
            RequireAttribute(taxSchemeId, "schemeName", "Tax Scheme Identifier");
            RequireAttribute(taxSchemeId, "schemeAgencyName", "United Nations Economic Commission for Europe");
            if (taxSchemeId.Value != "1000")
                throw new InvalidOperationException("El código del tributo IGV debe ser 1000.");
        }

        var expectedLineNumber = 1;
        decimal lineTaxSum = 0m;
        foreach (var line in lines)
        {
            var lineId = RequireElement(line, Cbc + "ID").Value;
            if (lineId != expectedLineNumber.ToString(CultureInfo.InvariantCulture))
                throw new InvalidOperationException("Los identificadores InvoiceLine deben ser consecutivos desde 1.");
            expectedLineNumber++;

            var quantity = RequireElement(line, Cbc + "InvoicedQuantity");
            if (!decimal.TryParse(quantity.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var quantityValue) ||
                quantityValue <= 0m)
                throw new InvalidOperationException("InvoicedQuantity debe ser una cantidad numérica mayor que cero.");
            RequireAttribute(quantity, "unitCodeListID", "UN/ECE rec 20");
            RequireAttribute(quantity, "unitCodeListAgencyName", "United Nations Economic Commission for Europe");

            var lineTaxTotal = RequireElement(line, Cac + "TaxTotal");
            var lineTaxSubtotals = lineTaxTotal.Elements(Cac + "TaxSubtotal").ToArray();
            if (lineTaxSubtotals.Length != 1)
                throw new InvalidOperationException("Cada línea gravada debe contener un único TaxSubtotal IGV.");
            var lineBase = ReadAmount(line, "LineExtensionAmount");
            if (lineBase <= 0m)
                throw new InvalidOperationException("Las operaciones gratuitas o líneas con base cero no están habilitadas para la factura estándar OmniStock.");
            var lineTaxAmount = ReadAmount(lineTaxTotal, "TaxAmount");
            lineTaxSum += lineTaxAmount;
            if (ReadAmount(lineTaxSubtotals[0], "TaxableAmount") != lineBase ||
                ReadAmount(lineTaxSubtotals[0], "TaxAmount") != lineTaxAmount ||
                lineTaxAmount != decimal.Round(lineBase * 0.18m, 2, MidpointRounding.AwayFromZero))
                throw new InvalidOperationException("La base y el IGV de cada línea deben coincidir y calcularse al 18 %.");
            var priceTypeCode = line.Element(Cac + "PricingReference")?
                .Element(Cac + "AlternativeConditionPrice")?.Element(Cbc + "PriceTypeCode")
                ?? throw new InvalidOperationException("Falta PriceTypeCode en la referencia de precio.");
            RequireAttribute(priceTypeCode, "listName", "SUNAT:Indicador de Tipo de Precio");
            RequireAttribute(priceTypeCode, "listAgencyName", "PE:SUNAT");
            RequireAttribute(priceTypeCode, "listURI", "urn:pe:gob:sunat:cpe:see:gem:catalogos:catalogo16");
            if (priceTypeCode.Value != "01")
                throw new InvalidOperationException("La factura estándar debe identificar el precio unitario oneroso con código 01.");

            var description = line.Element(Cac + "Item")?.Element(Cbc + "Description")?.Value;
            if (string.IsNullOrWhiteSpace(description))
                throw new InvalidOperationException("Cada línea de factura requiere una descripción de artículo no vacía.");

            var price = ReadAmount(RequireElement(line, Cac + "Price"), "PriceAmount");
            if (price <= 0m)
                throw new InvalidOperationException("Las líneas gratuitas o con precio unitario cero requieren una modalidad tributaria aún no habilitada.");
            var alternativePrice = line.Element(Cac + "PricingReference")?
                .Element(Cac + "AlternativeConditionPrice")
                ?? throw new InvalidOperationException("Falta AlternativeConditionPrice en la referencia de precio.");
            ReadAmount(alternativePrice, "PriceAmount");
        }

        if (lineTaxSum != taxAmount)
            throw new InvalidOperationException("La suma del IGV de las líneas no coincide con el TaxTotal global.");

        // UBL 2.1 requires at least one foreign-namespace child inside ExtensionContent.
        // Before signing, the real invoice intentionally keeps this container empty; validate a
        // schema-only copy with a neutral placeholder so validation never mutates the signed payload.
        var schemaDocument = new XDocument(document);
        XNamespace ext = "urn:oasis:names:specification:ubl:schema:xsd:CommonExtensionComponents-2";
        var extensionContents = schemaDocument.Descendants(ext + "ExtensionContent").ToArray();
        foreach (var extensionContent in extensionContents.Where(element => !element.Elements().Any()))
            extensionContent.Add(new XElement(XNamespace.Get("urn:omnistock:ubl-validation") + "Placeholder"));

        var schemaErrors = Validator.Validate(schemaDocument)
            .Where(error => error.Severity == XmlSeverityType.Error)
            .Select(error => error.Message)
            .Take(8)
            .ToArray();
        if (schemaErrors.Length > 0)
            throw new InvalidOperationException("El XML no cumple el esquema oficial UBL 2.1: " + string.Join(" | ", schemaErrors));
    }

    private static void ValidatePaymentTerms(XElement root, decimal invoiceTotal, DateOnly issueDate)
    {
        var terms = root.Elements(Cac + "PaymentTerms").ToArray();
        if (terms.Length == 0)
            throw new InvalidOperationException("Falta cac:PaymentTerms/cbc:ID=FormaPago requerido por SUNAT (3244).");

        foreach (var term in terms)
        {
            if (term.Elements(Cbc + "ID").Count() != 1 ||
                term.Elements(Cbc + "PaymentMeansID").Count() != 1)
                throw new InvalidOperationException("Cada cac:PaymentTerms debe contener un único ID y un único PaymentMeansID (regla SUNAT 3461).");
            RequireValue(term, Cbc + "ID", "FormaPago");
        }

        var paymentMeans = terms.Select(term => RequireElement(term, Cbc + "PaymentMeansID").Value).ToArray();
        var cashCount = paymentMeans.Count(value => value == "Contado");
        var creditCount = paymentMeans.Count(value => value == "Credito");
        if (cashCount == 1 && creditCount == 0 && paymentMeans.Length == 1)
        {
            if (terms[0].Element(Cbc + "Amount") is not null || terms[0].Element(Cbc + "PaymentDueDate") is not null)
                throw new InvalidOperationException("La forma de pago Contado no debe incluir monto pendiente ni fecha de cuota.");
            return;
        }

        if (cashCount != 0 || creditCount != 1)
            throw new InvalidOperationException("La factura debe indicar una sola forma de pago: Contado o Credito.");

        var creditTerm = terms.Single(term => term.Element(Cbc + "PaymentMeansID")?.Value == "Credito");
        var pendingAmount = ReadAmount(creditTerm, "Amount");
        if (pendingAmount <= 0m || pendingAmount > invoiceTotal)
            throw new InvalidOperationException("El monto neto pendiente de la factura al crédito debe ser positivo y no superar el total.");

        var installments = terms.Where(term =>
            term.Element(Cbc + "PaymentMeansID")?.Value.StartsWith("Cuota", StringComparison.Ordinal) == true).ToArray();
        if (installments.Length == 0 || installments.Length != terms.Length - 1)
            throw new InvalidOperationException("La factura al crédito debe incluir al menos una cuota y no puede mezclar otros tipos de pago.");

        var identifiers = new HashSet<string>(StringComparer.Ordinal);
        var expectedNumber = 1;
        decimal installmentTotal = 0m;
        foreach (var installment in installments)
        {
            var id = RequireElement(installment, Cbc + "PaymentMeansID").Value;
            if (!Regex.IsMatch(id, "^Cuota[0-9]{3}$", RegexOptions.CultureInvariant) ||
                id != $"Cuota{expectedNumber:D3}" || !identifiers.Add(id))
                throw new InvalidOperationException("Los identificadores de cuotas deben ser únicos y consecutivos desde Cuota001.");

            var amount = ReadAmount(installment, "Amount");
            if (amount <= 0m)
                throw new InvalidOperationException("El importe de cada cuota debe ser mayor que cero.");
            installmentTotal += amount;

            var dueDateText = RequireElement(installment, Cbc + "PaymentDueDate").Value;
            if (!DateOnly.TryParseExact(dueDateText, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var dueDate) || dueDate <= issueDate)
                throw new InvalidOperationException("La fecha de vencimiento de cada cuota debe ser válida y posterior a la emisión.");
            expectedNumber++;
        }

        if (decimal.Round(installmentTotal, 2, MidpointRounding.AwayFromZero) !=
            decimal.Round(pendingAmount, 2, MidpointRounding.AwayFromZero))
            throw new InvalidOperationException("La suma de las cuotas no coincide con el monto neto pendiente de pago.");
    }

    private static void ValidateIssuerPartyLegalEntity(XElement root)
    {
        var registrationName = root.Element(Cac + "AccountingSupplierParty")?
            .Element(Cac + "Party")?.Element(Cac + "PartyLegalEntity")?
            .Element(Cbc + "RegistrationName");
        if (string.IsNullOrWhiteSpace(registrationName?.Value))
            throw new InvalidOperationException("Falta PartyLegalEntity/RegistrationName del emisor requerido por SUNAT.");
    }

    private static void ValidateCustomerPartyLegalEntity(XElement root)
    {
        var registrationName = root.Element(Cac + "AccountingCustomerParty")?
            .Element(Cac + "Party")?.Element(Cac + "PartyLegalEntity")?
            .Element(Cbc + "RegistrationName");
        if (registrationName is null || string.IsNullOrWhiteSpace(registrationName.Value))
            throw new InvalidOperationException("Falta PartyLegalEntity/RegistrationName del receptor requerido por SUNAT.");
    }

    private static void ValidateCustomerPartyIdentification(XElement root)
    {
        var identification = root.Element(Cac + "AccountingCustomerParty")?
            .Element(Cac + "Party")?.Element(Cac + "PartyIdentification")?
            .Element(Cbc + "ID")
            ?? throw new InvalidOperationException("Falta PartyIdentification/ID del receptor requerido por SUNAT.");
        RequireAttribute(identification, "schemeID", "6");
        RequireAttribute(identification, "schemeName", "SUNAT:Identificador de Documento de Identidad");
        RequireAttribute(identification, "schemeAgencyName", "PE:SUNAT");
        RequireAttribute(identification, "schemeURI", "urn:pe:gob:sunat:cpe:see:gem:catalogos:catalogo06");
        if (identification.Value.Length != 11 || identification.Value.Any(character => character is < '0' or > '9'))
            throw new InvalidOperationException("El RUC en PartyIdentification del receptor debe contener once dígitos.");
    }

    private static void ValidateIssuerPartyIdentification(XElement root)
    {
        var identification = root.Element(Cac + "AccountingSupplierParty")?
            .Element(Cac + "Party")?.Element(Cac + "PartyIdentification")?
            .Element(Cbc + "ID")
            ?? throw new InvalidOperationException("Falta PartyIdentification/ID del emisor requerido por SUNAT.");
        RequireAttribute(identification, "schemeID", "6");
        RequireAttribute(identification, "schemeName", "SUNAT:Identificador de Documento de Identidad");
        RequireAttribute(identification, "schemeAgencyName", "PE:SUNAT");
        RequireAttribute(identification, "schemeURI", "urn:pe:gob:sunat:cpe:see:gem:catalogos:catalogo06");
        if (identification.Value.Length != 11 || identification.Value.Any(character => character is < '0' or > '9'))
            throw new InvalidOperationException("El RUC en PartyIdentification del emisor debe contener once dígitos.");
    }

    private static void ValidatePartyTaxScheme(XElement root, XName partyName, bool issuer)
    {
        var party = root.Element(partyName)?.Element(Cac + "Party")
            ?? throw new InvalidOperationException($"Falta la estructura Party de {partyName.LocalName}.");
        var taxScheme = party.Element(Cac + "PartyTaxScheme")
            ?? throw new InvalidOperationException($"Falta PartyTaxScheme en {partyName.LocalName}.");
        if (string.IsNullOrWhiteSpace(taxScheme.Element(Cbc + "RegistrationName")?.Value))
            throw new InvalidOperationException($"Falta RegistrationName en {partyName.LocalName}.");

        var companyId = taxScheme.Element(Cbc + "CompanyID")
            ?? throw new InvalidOperationException($"Falta CompanyID en {partyName.LocalName}.");
        RequireAttribute(companyId, "schemeID", "6");
        RequireAttribute(companyId, "schemeName", "SUNAT:Identificador de Documento de Identidad");
        RequireAttribute(companyId, "schemeAgencyName", "PE:SUNAT");
        RequireAttribute(companyId, "schemeURI", "urn:pe:gob:sunat:cpe:see:gem:catalogos:catalogo06");
        if (companyId.Value.Length != 11 || companyId.Value.Any(character => character is < '0' or > '9'))
            throw new InvalidOperationException($"El RUC de {(issuer ? "emisor" : "comprador")} debe contener once dígitos.");

        if (taxScheme.Element(Cac + "TaxScheme")?.Element(Cbc + "ID") is null)
            throw new InvalidOperationException($"Falta TaxScheme/ID en {partyName.LocalName}.");

        if (issuer && taxScheme.Element(Cac + "RegistrationAddress")?.Element(Cbc + "AddressTypeCode")?.Value != "0000")
            throw new InvalidOperationException("El emisor debe identificar su domicilio fiscal con AddressTypeCode 0000.");

        if (issuer)
        {
            var annexCode = party.Element(Cac + "PartyLegalEntity")?
                .Element(Cac + "RegistrationAddress")?.Element(Cbc + "AddressTypeCode")?.Value;
            if (annexCode != "0000")
                throw new InvalidOperationException("Falta el código de local anexo del emisor en PartyLegalEntity/RegistrationAddress/AddressTypeCode (0000).");
        }
    }

    private static XElement RequireElement(XElement parent, XName name) =>
        parent.Element(name) ?? throw new InvalidOperationException($"Falta el elemento UBL obligatorio {name.LocalName}.");

    private static void RequireValue(XElement parent, XName name, string expected)
    {
        if (RequireElement(parent, name).Value != expected)
            throw new InvalidOperationException($"El elemento UBL {name.LocalName} debe contener {expected}.");
    }

    private static void RequireAttribute(XElement element, string name, string expected)
    {
        if ((string?)element.Attribute(name) != expected)
            throw new InvalidOperationException($"El atributo {name} de {element.Name.LocalName} no cumple la especificación SUNAT.");
    }

    private static decimal ReadAmount(XElement parent, string localName)
    {
        var element = RequireElement(parent, Cbc + localName);
        if ((string?)element.Attribute("currencyID") != "PEN")
            throw new InvalidOperationException($"El importe {localName} debe declarar la moneda PEN.");
        return decimal.Parse(element.Value, NumberStyles.Number, CultureInfo.InvariantCulture);
    }
}
