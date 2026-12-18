using System.ComponentModel.DataAnnotations;
namespace InventoryAPI.Models.DTO;
public sealed record SaveDocumentPrintTemplateRequest([Required] string TemplateJson, int? ExpectedVersion);
public sealed record DocumentPrintTemplateResponse(string DocumentType, string TemplateJson, int Version, DateTime UpdatedAtUtc);