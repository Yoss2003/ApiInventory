using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace InventoryAPI.Services;

/// <summary>
/// Dispatches post-signature validation according to the actual UBL document type.
/// Invoices and SUNAT daily summaries have different root elements and UBL versions.
/// </summary>
public static class SunatSignedDocumentContract
{
    private static readonly XNamespace Invoice = "urn:oasis:names:specification:ubl:schema:xsd:Invoice-2";
    private static readonly XNamespace Summary = "urn:sunat:names:specification:ubl:peru:schema:xsd:SummaryDocuments-1";
    private static readonly XNamespace Cbc = "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2";
    private static readonly XNamespace Cac = "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2";
    private static readonly XNamespace Sac = "urn:sunat:names:specification:ubl:peru:schema:xsd:SunatAggregateComponents-1";

    public static void Validate(XDocument document)
    {
        var root = document.Root?.Name;

        if (root == Invoice + "Invoice")
        {
            SunatInvoiceXmlContract.Validate(document);
            return;
        }

        if (root == Summary + "SummaryDocuments")
        {
            ValidateSummary(document.Root!);
            return;
        }

        throw new InvalidOperationException(
            "El documento firmado debe tener una raíz UBL Invoice 2.1 o SummaryDocuments 2.0.");
    }

    private static void ValidateSummary(XElement root)
    {
        RequireValue(root, Cbc + "UBLVersionID", "2.0");
        RequireValue(root, Cbc + "CustomizationID", "1.1");

        var id = Required(root, Cbc + "ID").Value;
        if (!Regex.IsMatch(id, "^RC-[0-9]{8}-[1-9][0-9]*$", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("El identificador del resumen SUNAT no tiene el formato RC esperado.");

        RequireDate(root, Cbc + "ReferenceDate");
        RequireDate(root, Cbc + "IssueDate");

        if (root.Element(Cac + "AccountingSupplierParty") is null)
            throw new InvalidOperationException("El resumen SUNAT no contiene AccountingSupplierParty.");

        var lines = root.Elements(Sac + "SummaryDocumentsLine").ToArray();
        if (lines.Length == 0)
            throw new InvalidOperationException("El resumen SUNAT debe contener al menos una SummaryDocumentsLine.");

        foreach (var line in lines)
        {
            Required(line, Cbc + "LineID");
            var documentType = Required(line, Cbc + "DocumentTypeCode").Value;
            if (documentType is not ("03" or "07" or "08"))
                throw new InvalidOperationException("El resumen SUNAT contiene un tipo de comprobante no permitido.");

            Required(line, Cbc + "ID");
            _ = Required(line, Cac + "Status").Element(Cbc + "ConditionCode")
                ?? throw new InvalidOperationException("La línea del resumen SUNAT no contiene ConditionCode.");
            Required(line, Sac + "TotalAmount");
            var payment = Required(line, Sac + "BillingPayment");
            Required(payment, Cbc + "PaidAmount");
            Required(payment, Cbc + "InstructionID");
            _ = Required(line, Cac + "TaxTotal").Element(Cbc + "TaxAmount")
                ?? throw new InvalidOperationException("La línea del resumen SUNAT no contiene TaxAmount.");
        }
    }

    private static void RequireDate(XElement parent, XName name)
    {
        var value = Required(parent, name).Value;
        if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out _))
            throw new InvalidOperationException($"La fecha UBL {name.LocalName} no tiene el formato yyyy-MM-dd.");
    }

    private static void RequireValue(XElement parent, XName name, string expected)
    {
        if (Required(parent, name).Value != expected)
            throw new InvalidOperationException($"El elemento UBL {name.LocalName} debe contener {expected}.");
    }

    private static XElement Required(XElement parent, XName name) =>
        parent.Element(name) ?? throw new InvalidOperationException($"Falta el elemento UBL obligatorio {name.LocalName}.");
}
