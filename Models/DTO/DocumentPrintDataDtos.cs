namespace InventoryAPI.Models.DTO;
public sealed record DocumentPrintItem(string Description,string Code,string Unit,decimal Quantity,decimal UnitPrice,decimal TaxableBase,decimal Tax,decimal Total);
public sealed record DocumentPrintDataResponse(
    string DocumentType,string DocumentNumber,string IssueDate,string Currency,
    string IssuerName,string IssuerRuc,string IssuerAddress,
    string CustomerName,string CustomerDocument,decimal Subtotal,decimal Tax,decimal Total,
    string AmountInWords,IReadOnlyList<DocumentPrintItem> Items,string TemplateJson,int TemplateVersion,string QrPayload);