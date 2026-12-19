using System.ComponentModel.DataAnnotations;

namespace InventoryAPI.Models.DTO;

public sealed record SaveCompanyDocumentDesignRequest(
    [Required, StringLength(80, MinimumLength = 2)] string Name,
    [Required] string InvoiceTemplateJson,
    [Required] string ReceiptTemplateJson,
    int ExpectedVersion);

public sealed record CompanyDocumentDesignResponse(
    int Id, string Name, string InvoiceTemplateJson, string ReceiptTemplateJson,
    bool IsActiveForInvoice, bool IsActiveForReceipt, int Version,
    DateTime CreatedAtUtc, DateTime UpdatedAtUtc);