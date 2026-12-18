using System.Globalization;
using System.Xml.Linq;
using InventoryAPI.Services;

namespace InventoryAPI.Tests;

public sealed class SunatInvoiceXmlContractTests
{
    [Theory]
    [InlineData("F001", 1, "F001-00000001")]
    [InlineData("f001", 2, "F001-00000002")]
    [InlineData("F001", 99999999, "F001-99999999")]
    public void FormatDocumentNumber_UsesEightDigitSequence(string series, int number, string expected)
    {
        Assert.Equal(expected, SunatInvoiceXmlContract.FormatDocumentNumber(series, number));
    }

    [Theory]
    [InlineData("20123456789", "01", "F001", 4, "20123456789-01-F001-00000004")]
    [InlineData("20123456789", "03", "B001", 27, "20123456789-03-B001-00000027")]
    public void FormatInvoiceFileName_UsesTheSamePaddedNumberAsTheXml(
        string issuerRuc, string documentType, string series, int number, string expected)
    {
        Assert.Equal(expected, SunatInvoiceXmlContract.FormatInvoiceFileName(issuerRuc, documentType, series, number));
    }

    [Theory]
    [InlineData("F01", 1)]
    [InlineData("F001", 0)]
    [InlineData("F001", 100000000)]
    [InlineData("F001-", 1)]
    public void FormatDocumentNumber_RejectsInvalidSeriesOrSequence(string series, int number)
    {
        Assert.Throws<InvalidOperationException>(() => SunatInvoiceXmlContract.FormatDocumentNumber(series, number));
    }

    [Fact]
    public void Validate_AcceptsInvoiceWithSunatRequiredTaxIdentityAndValidUblSchema()
    {
        SunatInvoiceXmlContract.Validate(CreateValidInvoice());
    }

    [Fact]
    public void Validate_RejectsInvoiceWithoutOperationProfile()
    {
        var document = CreateValidInvoice();
        document.Root!.Element(Cbc + "ProfileID")!.Remove();

        var exception = Assert.Throws<InvalidOperationException>(() => SunatInvoiceXmlContract.Validate(document));
        Assert.Contains("ProfileID", exception.Message);
    }

    [Fact]
    public void Validate_RejectsInvoiceWithoutBuyerPartyTaxScheme()
    {
        var document = CreateValidInvoice();
        document.Root!.Element(Cac + "AccountingCustomerParty")!.Element(Cac + "Party")!
            .Element(Cac + "PartyTaxScheme")!.Remove();

        var exception = Assert.Throws<InvalidOperationException>(() => SunatInvoiceXmlContract.Validate(document));
        Assert.Contains("PartyTaxScheme", exception.Message);
    }

    [Fact]
    public void Validate_RejectsInvoiceWithoutBuyerPartyLegalEntityRegistrationName()
    {
        var document = CreateValidInvoice();
        document.Root!.Element(Cac + "AccountingCustomerParty")!.Element(Cac + "Party")!
            .Element(Cac + "PartyLegalEntity")!.Remove();

        var exception = Assert.Throws<InvalidOperationException>(() => SunatInvoiceXmlContract.Validate(document));
        Assert.Contains("PartyLegalEntity/RegistrationName del receptor", exception.Message);
    }

    [Fact]
    public void Validate_RejectsInvoiceWithoutBuyerPartyIdentification()
    {
        var document = CreateValidInvoice();
        document.Root!.Element(Cac + "AccountingCustomerParty")!.Element(Cac + "Party")!
            .Element(Cac + "PartyIdentification")!.Remove();

        var exception = Assert.Throws<InvalidOperationException>(() => SunatInvoiceXmlContract.Validate(document));
        Assert.Contains("PartyIdentification/ID del receptor", exception.Message);
    }

    [Fact]
    public void Validate_RejectsInconsistentTaxTotals()
    {
        var document = CreateValidInvoice();
        document.Root!.Element(Cac + "TaxTotal")!.Element(Cbc + "TaxAmount")!.Value = "17.99";

        Assert.Throws<InvalidOperationException>(() => SunatInvoiceXmlContract.Validate(document));
    }

    [Fact]
    public void SignedDocumentContract_AcceptsSunatSummaryDocuments()
    {
        SunatSignedDocumentContract.Validate(CreateValidSummary());
    }

    [Fact]
    public void Validate_RejectsInvoiceWithoutIssuerPartyLegalEntityRegistrationName()
    {
        var document = CreateValidInvoice();
        document.Root!.Element(Cac + "AccountingSupplierParty")!.Element(Cac + "Party")!
            .Element(Cac + "PartyLegalEntity")!.Remove();

        var exception = Assert.Throws<InvalidOperationException>(() => SunatInvoiceXmlContract.Validate(document));
        Assert.Contains("PartyLegalEntity/RegistrationName", exception.Message);
    }

    [Fact]
    public void Validate_RejectsInvoiceWithoutIssuerAnnexCode()
    {
        var document = CreateValidInvoice();
        document.Root!.Element(Cac + "AccountingSupplierParty")!.Element(Cac + "Party")!
            .Element(Cac + "PartyLegalEntity")!.Element(Cac + "RegistrationAddress")!.Remove();

        var exception = Assert.Throws<InvalidOperationException>(() => SunatInvoiceXmlContract.Validate(document));
        Assert.Contains("código de local anexo", exception.Message);
    }

    [Fact]
    public void Validate_RejectsInvoiceWithoutIssuerPartyIdentification()
    {
        var document = CreateValidInvoice();
        document.Root!.Element(Cac + "AccountingSupplierParty")!.Element(Cac + "Party")!
            .Element(Cac + "PartyIdentification")!.Remove();

        var exception = Assert.Throws<InvalidOperationException>(() => SunatInvoiceXmlContract.Validate(document));
        Assert.Contains("PartyIdentification", exception.Message);
    }

    [Fact]
    public void SignedDocumentContract_RejectsSummaryWithoutCbcInstructionId()
    {
        var document = CreateValidSummary();
        document.Descendants(Sac + "BillingPayment").Single()
            .Element(Cbc + "InstructionID")!.Remove();

        var exception = Assert.Throws<InvalidOperationException>(
            () => SunatSignedDocumentContract.Validate(document));

        Assert.Contains("InstructionID", exception.Message);
    }

    [Theory]
    [InlineData("soap-env:Client.0306", "cvc-wildcard 2: unrecognized element {urn:oasis:names:specification:ubl:schema:xsd:SummaryDocuments-2}SummaryDocuments", true)]
    [InlineData("soap-env:Client.0306", "unrecognized element SummaryDocuments-2", false)]
    [InlineData("soap-env:Client.0306", "unrecognized element SummaryDocuments-1", false)]
    [InlineData("soap-env:Client.1008", "unrecognized element SummaryDocuments-2", false)]
    public void IsLegacySummaryNamespaceRejection_RequiresExplicitMatchingSunatFault(
        string code, string message, bool expected)
    {
        const string legacyXml = "<SummaryDocuments xmlns=\"urn:oasis:names:specification:ubl:schema:xsd:SummaryDocuments-2\" />";
        Assert.Equal(expected,
            SunatCpeProcessor.IsLegacySummaryNamespaceRejection(legacyXml, code, message));
    }

    [Fact]
    public void SignedDocumentContract_RejectsOasisSummaryNamespace()
    {
        XNamespace wrongSummary = "urn:oasis:names:specification:ubl:schema:xsd:SummaryDocuments-1";
        var document = new XDocument(new XElement(wrongSummary + "SummaryDocuments"));

        var exception = Assert.Throws<InvalidOperationException>(
            () => SunatSignedDocumentContract.Validate(document));

        Assert.Contains("raíz UBL", exception.Message);
    }

    [Fact]
    public void IsLegacySummaryNamespaceRejection_RecognizesTheIncorrectOasisSummaryDocuments1Namespace()
    {
        const string wrongXml = "<SummaryDocuments xmlns=\"urn:oasis:names:specification:ubl:schema:xsd:SummaryDocuments-1\" />";
        const string fault = "unrecognized element {urn:oasis:names:specification:ubl:schema:xsd:SummaryDocuments-1}SummaryDocuments";

        Assert.True(SunatCpeProcessor.IsLegacySummaryNamespaceRejection(
            wrongXml, "soap-env:Client.0306", fault));
    }

    [Fact]
    public void SignedDocumentContract_RejectsUnknownUblRoot()
    {
        var document = new XDocument(new XElement("CreditNote"));

        var exception = Assert.Throws<InvalidOperationException>(
            () => SunatSignedDocumentContract.Validate(document));

        Assert.Contains("raíz UBL", exception.Message);
    }

    private static readonly XNamespace Summary = "urn:sunat:names:specification:ubl:peru:schema:xsd:SummaryDocuments-1";
    private static XDocument CreateValidSummary() =>
        new(new XElement(Summary + "SummaryDocuments",
            new XElement(Cbc + "UBLVersionID", "2.0"),
            new XElement(Cbc + "CustomizationID", "1.1"),
            new XElement(Cbc + "ID", "RC-20261217-1"),
            new XElement(Cbc + "ReferenceDate", "2026-12-17"),
            new XElement(Cbc + "IssueDate", "2026-12-17"),
            new XElement(Cac + "AccountingSupplierParty"),
            new XElement(Sac + "SummaryDocumentsLine",
                new XElement(Cbc + "LineID", "1"),
                new XElement(Cbc + "DocumentTypeCode", "03"),
                new XElement(Cbc + "ID", "B001-1"),
                new XElement(Cac + "Status", new XElement(Cbc + "ConditionCode", "1")),
                new XElement(Sac + "TotalAmount", new XAttribute("currencyID", "PEN"), "118.00"),
                new XElement(Sac + "BillingPayment",
                    new XElement(Cbc + "PaidAmount", new XAttribute("currencyID", "PEN"), "100.00"),
                    new XElement(Cbc + "InstructionID", "01")),
                new XElement(Cac + "TaxTotal",
                    new XElement(Cbc + "TaxAmount", new XAttribute("currencyID", "PEN"), "18.00")))));

    private static readonly XNamespace Inv = "urn:oasis:names:specification:ubl:schema:xsd:Invoice-2";
    private static readonly XNamespace Cbc = "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2";
    private static readonly XNamespace Cac = "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2";
    private static readonly XNamespace Ext = "urn:oasis:names:specification:ubl:schema:xsd:CommonExtensionComponents-2";
    private static readonly XNamespace Sac = "urn:sunat:names:specification:ubl:peru:schema:xsd:SunatAggregateComponents-1";

    private static XElement Amount(string name, decimal value) =>
        new(Cbc + name, new XAttribute("currencyID", "PEN"), value.ToString("0.00", CultureInfo.InvariantCulture));

    private static XElement Party(string ruc, string name, bool issuer) =>
        new(Cac + "Party",
            new XElement(Cac + "PartyIdentification",
                new XElement(Cbc + "ID",
                    new XAttribute("schemeID", "6"),
                    new XAttribute("schemeName", "SUNAT:Identificador de Documento de Identidad"),
                    new XAttribute("schemeAgencyName", "PE:SUNAT"),
                    new XAttribute("schemeURI", "urn:pe:gob:sunat:cpe:see:gem:catalogos:catalogo06"),
                    ruc)),
            new XElement(Cac + "PartyName", new XElement(Cbc + "Name", name)),
            new XElement(Cac + "PartyTaxScheme",
                new XElement(Cbc + "RegistrationName", name),
                new XElement(Cbc + "CompanyID",
                    new XAttribute("schemeID", "6"),
                    new XAttribute("schemeName", "SUNAT:Identificador de Documento de Identidad"),
                    new XAttribute("schemeAgencyName", "PE:SUNAT"),
                    new XAttribute("schemeURI", "urn:pe:gob:sunat:cpe:see:gem:catalogos:catalogo06"),
                    ruc),
                issuer ? new XElement(Cac + "RegistrationAddress",
                    new XElement(Cbc + "ID", "150101"),
                    new XElement(Cbc + "AddressTypeCode", "0000")) : null,
                new XElement(Cac + "TaxScheme", new XElement(Cbc + "ID", "-"))),
            issuer ? new XElement(Cac + "PartyLegalEntity",
                new XElement(Cbc + "RegistrationName", name)) : null,
            issuer ? new XElement(Cac + "PartyLegalEntity",
                new XElement(Cbc + "RegistrationName", name),
                new XElement(Cac + "RegistrationAddress",
                    new XElement(Cbc + "AddressTypeCode", "0000"))) : null);

    private static XElement TaxCategory() =>
        new(Cac + "TaxCategory",
            new XElement(Cbc + "ID",
                new XAttribute("schemeID", "UN/ECE 5305"),
                new XAttribute("schemeName", "Tax Category Identifier"),
                new XAttribute("schemeAgencyName", "United Nations Economic Commission for Europe"), "S"),
            new XElement(Cbc + "Percent", "18.00"),
            new XElement(Cbc + "TaxExemptionReasonCode",
                new XAttribute("listAgencyName", "PE:SUNAT"),
                new XAttribute("listName", "SUNAT:Codigo de Tipo de Afectación del IGV"),
                new XAttribute("listURI", "urn:pe:gob:sunat:cpe:see:gem:catalogos:catalogo07"), "10"),
            new XElement(Cac + "TaxScheme",
                new XElement(Cbc + "ID",
                    new XAttribute("schemeID", "UN/ECE 5153"),
                    new XAttribute("schemeName", "Tax Scheme Identifier"),
                    new XAttribute("schemeAgencyName", "United Nations Economic Commission for Europe"), "1000"),
                new XElement(Cbc + "Name", "IGV"),
                new XElement(Cbc + "TaxTypeCode", "VAT")));

    private static XDocument CreateValidInvoice() =>
        new(new XElement(Inv + "Invoice",
            new XAttribute(XNamespace.Xmlns + "cac", Cac),
            new XAttribute(XNamespace.Xmlns + "cbc", Cbc),
            new XAttribute(XNamespace.Xmlns + "ext", Ext),
            new XElement(Ext + "UBLExtensions",
                new XElement(Ext + "UBLExtension", new XElement(Ext + "ExtensionContent"))),
            new XElement(Cbc + "UBLVersionID", "2.1"),
            new XElement(Cbc + "CustomizationID", "2.0"),
            new XElement(Cbc + "ProfileID",
                new XAttribute("schemeName", "SUNAT:Identificador de Tipo de Operación"),
                new XAttribute("schemeAgencyName", "PE:SUNAT"),
                new XAttribute("schemeURI", "urn:pe:gob:sunat:cpe:see:gem:catalogos:catalogo17"), "0101"),
            new XElement(Cbc + "ID", "F001-00000001"),
            new XElement(Cbc + "IssueDate", "2026-12-17"),
            new XElement(Cbc + "IssueTime", "12:00:00"),
            new XElement(Cbc + "InvoiceTypeCode",
                new XAttribute("listAgencyName", "PE:SUNAT"),
                new XAttribute("listName", "SUNAT:Identificador de Tipo de Documento"),
                new XAttribute("listURI", "urn:pe:gob:sunat:cpe:see:gem:catalogos:catalogo01"), "01"),
            new XElement(Cbc + "DocumentCurrencyCode",
                new XAttribute("listID", "ISO 4217 Alpha"),
                new XAttribute("listName", "Currency"),
                new XAttribute("listAgencyName", "United Nations Economic Commission for Europe"), "PEN"),
            new XElement(Cbc + "LineCountNumeric", "1"),
            new XElement(Cac + "Signature",
                new XElement(Cbc + "ID", "F001-00000001"),
                new XElement(Cac + "SignatoryParty",
                    new XElement(Cac + "PartyIdentification", new XElement(Cbc + "ID", "20123456789")),
                    new XElement(Cac + "PartyName", new XElement(Cbc + "Name", "EMISOR SAC"))),
                new XElement(Cac + "DigitalSignatureAttachment",
                    new XElement(Cac + "ExternalReference", new XElement(Cbc + "URI", "#signatureOmniStock")))),
            new XElement(Cac + "AccountingSupplierParty", Party("20123456789", "EMISOR SAC", true)),
            new XElement(Cac + "AccountingCustomerParty", Party("20987654321", "CLIENTE SAC", false)),
            new XElement(Cac + "TaxTotal",
                Amount("TaxAmount", 18m),
                new XElement(Cac + "TaxSubtotal",
                    Amount("TaxableAmount", 100m),
                    Amount("TaxAmount", 18m),
                    TaxCategory())),
            new XElement(Cac + "LegalMonetaryTotal",
                Amount("LineExtensionAmount", 100m),
                Amount("TaxExclusiveAmount", 100m),
                Amount("TaxInclusiveAmount", 118m),
                Amount("PayableAmount", 118m)),
            new XElement(Cac + "InvoiceLine",
                new XElement(Cbc + "ID", "1"),
                new XElement(Cbc + "InvoicedQuantity",
                    new XAttribute("unitCode", "NIU"),
                    new XAttribute("unitCodeListID", "UN/ECE rec 20"),
                    new XAttribute("unitCodeListAgencyName", "United Nations Economic Commission for Europe"), "1"),
                Amount("LineExtensionAmount", 100m),
                new XElement(Cac + "PricingReference",
                    new XElement(Cac + "AlternativeConditionPrice",
                        Amount("PriceAmount", 118m),
                        new XElement(Cbc + "PriceTypeCode",
                            new XAttribute("listName", "SUNAT:Indicador de Tipo de Precio"),
                            new XAttribute("listAgencyName", "PE:SUNAT"),
                            new XAttribute("listURI", "urn:pe:gob:sunat:cpe:see:gem:catalogos:catalogo16"), "01"))),
                new XElement(Cac + "TaxTotal",
                    Amount("TaxAmount", 18m),
                    new XElement(Cac + "TaxSubtotal",
                        Amount("TaxableAmount", 100m),
                        Amount("TaxAmount", 18m),
                        TaxCategory())),
                new XElement(Cac + "Item",
                    new XElement(Cbc + "Description", "Producto de prueba"),
                    new XElement(Cac + "SellersItemIdentification", new XElement(Cbc + "ID", "SKU-1"))),
                new XElement(Cac + "Price", Amount("PriceAmount", 100m)))));
}

    {
        var document = CreateValidInvoice();
        document.Root!.Element(Cac + "AccountingCustomerParty")!.Element(Cac + "Party")!
            .Element(Cac + "PartyIdentification")!.Remove();

        var exception = Assert.Throws<InvalidOperationException>(() => SunatInvoiceXmlContract.Validate(document));
        Assert.Contains("PartyIdentification/ID del receptor", exception.Message);
    }

    [Fact]
    public void Validate_RejectsInconsistentTaxTotals()
    {
        var document = CreateValidInvoice();
        document.Root!.Element(Cac + "TaxTotal")!.Element(Cbc + "TaxAmount")!.Value = "17.99";

        Assert.Throws<InvalidOperationException>(() => SunatInvoiceXmlContract.Validate(document));
    }

    [Fact]
    public void SignedDocumentContract_AcceptsSunatSummaryDocuments()
    {
        SunatSignedDocumentContract.Validate(CreateValidSummary());
    }

    [Fact]
    public void Validate_RejectsInvoiceWithoutIssuerPartyLegalEntityRegistrationName()
    {
        var document = CreateValidInvoice();
        document.Root!.Element(Cac + "AccountingSupplierParty")!.Element(Cac + "Party")!
            .Element(Cac + "PartyLegalEntity")!.Remove();

        var exception = Assert.Throws<InvalidOperationException>(() => SunatInvoiceXmlContract.Validate(document));
        Assert.Contains("PartyLegalEntity/RegistrationName", exception.Message);
    }

    [Fact]
    public void Validate_RejectsInvoiceWithoutIssuerAnnexCode()
    {
        var document = CreateValidInvoice();
        document.Root!.Element(Cac + "AccountingSupplierParty")!.Element(Cac + "Party")!
            .Element(Cac + "PartyLegalEntity")!.Element(Cac + "RegistrationAddress")!.Remove();

        var exception = Assert.Throws<InvalidOperationException>(() => SunatInvoiceXmlContract.Validate(document));
        Assert.Contains("código de local anexo", exception.Message);
    }

    [Fact]
    public void Validate_RejectsInvoiceWithoutIssuerPartyIdentification()
    {
        var document = CreateValidInvoice();
        document.Root!.Element(Cac + "AccountingSupplierParty")!.Element(Cac + "Party")!
            .Element(Cac + "PartyIdentification")!.Remove();

        var exception = Assert.Throws<InvalidOperationException>(() => SunatInvoiceXmlContract.Validate(document));
        Assert.Contains("PartyIdentification", exception.Message);
    }

    [Fact]
    public void SignedDocumentContract_RejectsSummaryWithoutCbcInstructionId()
    {
        var document = CreateValidSummary();
        document.Descendants(Sac + "BillingPayment").Single()
            .Element(Cbc + "InstructionID")!.Remove();

        var exception = Assert.Throws<InvalidOperationException>(
            () => SunatSignedDocumentContract.Validate(document));

        Assert.Contains("InstructionID", exception.Message);
    }

    [Theory]
    [InlineData("soap-env:Client.0306", "cvc-wildcard 2: unrecognized element {urn:oasis:names:specification:ubl:schema:xsd:SummaryDocuments-2}SummaryDocuments", true)]
    [InlineData("soap-env:Client.0306", "unrecognized element SummaryDocuments-2", false)]
    [InlineData("soap-env:Client.0306", "unrecognized element SummaryDocuments-1", false)]
    [InlineData("soap-env:Client.1008", "unrecognized element SummaryDocuments-2", false)]
    public void IsLegacySummaryNamespaceRejection_RequiresExplicitMatchingSunatFault(
        string code, string message, bool expected)
    {
        const string legacyXml = "<SummaryDocuments xmlns=\"urn:oasis:names:specification:ubl:schema:xsd:SummaryDocuments-2\" />";
        Assert.Equal(expected,
            SunatCpeProcessor.IsLegacySummaryNamespaceRejection(legacyXml, code, message));
    }

    [Fact]
    public void SignedDocumentContract_RejectsOasisSummaryNamespace()
    {
        XNamespace wrongSummary = "urn:oasis:names:specification:ubl:schema:xsd:SummaryDocuments-1";
        var document = new XDocument(new XElement(wrongSummary + "SummaryDocuments"));

        var exception = Assert.Throws<InvalidOperationException>(
            () => SunatSignedDocumentContract.Validate(document));

        Assert.Contains("raíz UBL", exception.Message);
    }

    [Fact]
    public void IsLegacySummaryNamespaceRejection_RecognizesTheIncorrectOasisSummaryDocuments1Namespace()
    {
        const string wrongXml = "<SummaryDocuments xmlns=\"urn:oasis:names:specification:ubl:schema:xsd:SummaryDocuments-1\" />";
        const string fault = "unrecognized element {urn:oasis:names:specification:ubl:schema:xsd:SummaryDocuments-1}SummaryDocuments";

        Assert.True(SunatCpeProcessor.IsLegacySummaryNamespaceRejection(
            wrongXml, "soap-env:Client.0306", fault));
    }

    [Fact]
    public void SignedDocumentContract_RejectsUnknownUblRoot()
    {
        var document = new XDocument(new XElement("CreditNote"));

        var exception = Assert.Throws<InvalidOperationException>(
            () => SunatSignedDocumentContract.Validate(document));

        Assert.Contains("raíz UBL", exception.Message);
    }

    private static readonly XNamespace Summary = "urn:sunat:names:specification:ubl:peru:schema:xsd:SummaryDocuments-1";
    private static XDocument CreateValidSummary() =>
        new(new XElement(Summary + "SummaryDocuments",
            new XElement(Cbc + "UBLVersionID", "2.0"),
            new XElement(Cbc + "CustomizationID", "1.1"),
            new XElement(Cbc + "ID", "RC-20261217-1"),
            new XElement(Cbc + "ReferenceDate", "2026-12-17"),
            new XElement(Cbc + "IssueDate", "2026-12-17"),
            new XElement(Cac + "AccountingSupplierParty"),
            new XElement(Sac + "SummaryDocumentsLine",
                new XElement(Cbc + "LineID", "1"),
                new XElement(Cbc + "DocumentTypeCode", "03"),
                new XElement(Cbc + "ID", "B001-1"),
                new XElement(Cac + "Status", new XElement(Cbc + "ConditionCode", "1")),
                new XElement(Sac + "TotalAmount", new XAttribute("currencyID", "PEN"), "118.00"),
                new XElement(Sac + "BillingPayment",
                    new XElement(Cbc + "PaidAmount", new XAttribute("currencyID", "PEN"), "100.00"),
                    new XElement(Cbc + "InstructionID", "01")),
                new XElement(Cac + "TaxTotal",
                    new XElement(Cbc + "TaxAmount", new XAttribute("currencyID", "PEN"), "18.00")))));

    private static readonly XNamespace Inv = "urn:oasis:names:specification:ubl:schema:xsd:Invoice-2";
    private static readonly XNamespace Cbc = "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2";
    private static readonly XNamespace Cac = "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2";
    private static readonly XNamespace Ext = "urn:oasis:names:specification:ubl:schema:xsd:CommonExtensionComponents-2";
    private static readonly XNamespace Sac = "urn:sunat:names:specification:ubl:peru:schema:xsd:SunatAggregateComponents-1";

    private static XElement Amount(string name, decimal value) =>
        new(Cbc + name, new XAttribute("currencyID", "PEN"), value.ToString("0.00", CultureInfo.InvariantCulture));

    private static XElement Party(string ruc, string name, bool issuer) =>
        new(Cac + "Party",
            new XElement(Cac + "PartyIdentification",
                new XElement(Cbc + "ID",
                    new XAttribute("schemeID", "6"),
                    new XAttribute("schemeName", "SUNAT:Identificador de Documento de Identidad"),
                    new XAttribute("schemeAgencyName", "PE:SUNAT"),
                    new XAttribute("schemeURI", "urn:pe:gob:sunat:cpe:see:gem:catalogos:catalogo06"),
                    ruc)),
            new XElement(Cac + "PartyName", new XElement(Cbc + "Name", name)),
            new XElement(Cac + "PartyTaxScheme",
                new XElement(Cbc + "RegistrationName", name),
                new XElement(Cbc + "CompanyID",
                    new XAttribute("schemeID", "6"),
                    new XAttribute("schemeName", "SUNAT:Identificador de Documento de Identidad"),
                    new XAttribute("schemeAgencyName", "PE:SUNAT"),
                    new XAttribute("schemeURI", "urn:pe:gob:sunat:cpe:see:gem:catalogos:catalogo06"),
                    ruc),
                issuer ? new XElement(Cac + "RegistrationAddress",
                    new XElement(Cbc + "ID", "150101"),
                    new XElement(Cbc + "AddressTypeCode", "0000")) : null,
                new XElement(Cac + "TaxScheme", new XElement(Cbc + "ID", "-"))),
            issuer ? new XElement(Cac + "PartyLegalEntity",
                new XElement(Cbc + "RegistrationName", name),
                new XElement(Cac + "RegistrationAddress",
                    new XElement(Cbc + "AddressTypeCode", "0000"))) : null);

    private static XElement TaxCategory() =>
        new(Cac + "TaxCategory",
            new XElement(Cbc + "ID",
                new XAttribute("schemeID", "UN/ECE 5305"),
                new XAttribute("schemeName", "Tax Category Identifier"),
                new XAttribute("schemeAgencyName", "United Nations Economic Commission for Europe"), "S"),
            new XElement(Cbc + "Percent", "18.00"),
            new XElement(Cbc + "TaxExemptionReasonCode",
                new XAttribute("listAgencyName", "PE:SUNAT"),
                new XAttribute("listName", "SUNAT:Codigo de Tipo de Afectación del IGV"),
                new XAttribute("listURI", "urn:pe:gob:sunat:cpe:see:gem:catalogos:catalogo07"), "10"),
            new XElement(Cac + "TaxScheme",
                new XElement(Cbc + "ID",
                    new XAttribute("schemeID", "UN/ECE 5153"),
                    new XAttribute("schemeName", "Tax Scheme Identifier"),
                    new XAttribute("schemeAgencyName", "United Nations Economic Commission for Europe"), "1000"),
                new XElement(Cbc + "Name", "IGV"),
                new XElement(Cbc + "TaxTypeCode", "VAT")));

    private static XDocument CreateValidInvoice() =>
        new(new XElement(Inv + "Invoice",
            new XAttribute(XNamespace.Xmlns + "cac", Cac),
            new XAttribute(XNamespace.Xmlns + "cbc", Cbc),
            new XAttribute(XNamespace.Xmlns + "ext", Ext),
            new XElement(Ext + "UBLExtensions",
                new XElement(Ext + "UBLExtension", new XElement(Ext + "ExtensionContent"))),
            new XElement(Cbc + "UBLVersionID", "2.1"),
            new XElement(Cbc + "CustomizationID", "2.0"),
            new XElement(Cbc + "ProfileID",
                new XAttribute("schemeName", "SUNAT:Identificador de Tipo de Operación"),
                new XAttribute("schemeAgencyName", "PE:SUNAT"),
                new XAttribute("schemeURI", "urn:pe:gob:sunat:cpe:see:gem:catalogos:catalogo17"), "0101"),
            new XElement(Cbc + "ID", "F001-00000001"),
            new XElement(Cbc + "IssueDate", "2026-12-17"),
            new XElement(Cbc + "IssueTime", "12:00:00"),
            new XElement(Cbc + "InvoiceTypeCode",
                new XAttribute("listAgencyName", "PE:SUNAT"),
                new XAttribute("listName", "SUNAT:Identificador de Tipo de Documento"),
                new XAttribute("listURI", "urn:pe:gob:sunat:cpe:see:gem:catalogos:catalogo01"), "01"),
            new XElement(Cbc + "DocumentCurrencyCode",
                new XAttribute("listID", "ISO 4217 Alpha"),
                new XAttribute("listName", "Currency"),
                new XAttribute("listAgencyName", "United Nations Economic Commission for Europe"), "PEN"),
            new XElement(Cbc + "LineCountNumeric", "1"),
            new XElement(Cac + "Signature",
                new XElement(Cbc + "ID", "F001-00000001"),
                new XElement(Cac + "SignatoryParty",
                    new XElement(Cac + "PartyIdentification", new XElement(Cbc + "ID", "20123456789")),
                    new XElement(Cac + "PartyName", new XElement(Cbc + "Name", "EMISOR SAC"))),
                new XElement(Cac + "DigitalSignatureAttachment",
                    new XElement(Cac + "ExternalReference", new XElement(Cbc + "URI", "#signatureOmniStock")))),
            new XElement(Cac + "AccountingSupplierParty", Party("20123456789", "EMISOR SAC", true)),
            new XElement(Cac + "AccountingCustomerParty", Party("20987654321", "CLIENTE SAC", false)),
            new XElement(Cac + "TaxTotal",
                Amount("TaxAmount", 18m),
                new XElement(Cac + "TaxSubtotal",
                    Amount("TaxableAmount", 100m),
                    Amount("TaxAmount", 18m),
                    TaxCategory())),
            new XElement(Cac + "LegalMonetaryTotal",
                Amount("LineExtensionAmount", 100m),
                Amount("TaxExclusiveAmount", 100m),
                Amount("TaxInclusiveAmount", 118m),
                Amount("PayableAmount", 118m)),
            new XElement(Cac + "InvoiceLine",
                new XElement(Cbc + "ID", "1"),
                new XElement(Cbc + "InvoicedQuantity",
                    new XAttribute("unitCode", "NIU"),
                    new XAttribute("unitCodeListID", "UN/ECE rec 20"),
                    new XAttribute("unitCodeListAgencyName", "United Nations Economic Commission for Europe"), "1"),
                Amount("LineExtensionAmount", 100m),
                new XElement(Cac + "PricingReference",
                    new XElement(Cac + "AlternativeConditionPrice",
                        Amount("PriceAmount", 118m),
                        new XElement(Cbc + "PriceTypeCode",
                            new XAttribute("listName", "SUNAT:Indicador de Tipo de Precio"),
                            new XAttribute("listAgencyName", "PE:SUNAT"),
                            new XAttribute("listURI", "urn:pe:gob:sunat:cpe:see:gem:catalogos:catalogo16"), "01"))),
                new XElement(Cac + "TaxTotal",
                    Amount("TaxAmount", 18m),
                    new XElement(Cac + "TaxSubtotal",
                        Amount("TaxableAmount", 100m),
                        Amount("TaxAmount", 18m),
                        TaxCategory())),
                new XElement(Cac + "Item",
                    new XElement(Cbc + "Description", "Producto de prueba"),
                    new XElement(Cac + "SellersItemIdentification", new XElement(Cbc + "ID", "SKU-1"))),
                new XElement(Cac + "Price", Amount("PriceAmount", 100m)))));
}
