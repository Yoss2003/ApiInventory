using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using ClosedXML.Excel;
using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Services.ImportExport;

/// <summary>
/// Parses article workbooks, resolves their references against live company catalogs,
/// and stores a short-lived preview. This service never writes operational inventory data.
/// </summary>
public sealed class ArticleImportBatchService(
    AppDbContext db,
    IInventoryScopeService inventoryScope) : IArticleImportBatchService
{
    public const int MaximumUploadBytes = 15 * 1024 * 1024;
    public const int MaximumRequestBytes = 16 * 1024 * 1024;
    public const int MaximumArticleRows = 5_000;
    public const int MaximumSeriesRows = 5_000;
    public static readonly TimeSpan BatchLifetime = TimeSpan.FromHours(24);

    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    private static readonly CultureInfo SpanishPeru = CultureInfo.GetCultureInfo("es-PE");

    public async Task<ArticleImportPreviewPage?> UploadAndAnalyzeAsync(
        Stream workbookStream,
        string originalFileName,
        int inventoryId,
        int companyId,
        int userId,
        bool isDeveloper,
        bool canManageMasterCatalog,
        int page = 1,
        int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workbookStream);

        if (!await CanWriteInventoryAsync(inventoryId, companyId, userId, isDeveloper, cancellationToken))
            return null;

        var safeFileName = Path.GetFileName((originalFileName ?? string.Empty).Replace('\\', '/'));
        if (string.IsNullOrWhiteSpace(safeFileName)) safeFileName = "articulos.xlsx";
        if (!string.Equals(Path.GetExtension(safeFileName), ".xlsx", StringComparison.OrdinalIgnoreCase))
            throw new ArticleImportValidationException(
                "unsupported_file_type", "Solo se admiten archivos .xlsx generados para OmniStock.");

        await using var buffer = new MemoryStream();
        await workbookStream.CopyToAsync(buffer, cancellationToken);
        if (buffer.Length == 0)
            throw new ArticleImportValidationException("empty_file", "El archivo está vacío.");
        if (buffer.Length > MaximumUploadBytes)
            throw new ArticleImportValidationException(
                "file_too_large", $"El archivo supera el límite de {MaximumUploadBytes / (1024 * 1024)} MB.");

        var bytes = buffer.ToArray();
        if (bytes.Length < 4 || bytes[0] != 0x50 || bytes[1] != 0x4B)
            throw new ArticleImportValidationException("invalid_xlsx", "El archivo no tiene una estructura XLSX válida.");

        var fileHash = Convert.ToHexString(SHA256.HashData(bytes));
        var now = DateTime.UtcNow;

        var duplicate = await db.ImportBatches
            .Where(batch =>
                batch.Module == ArticleExcelSchema.Module &&
                batch.CompanyId == companyId &&
                batch.InventoryId == inventoryId &&
                batch.UserId == userId &&
                batch.FileHashSha256 == fileHash &&
                batch.Status == ImportBatchStatuses.PendingReview &&
                batch.ExpiresAtUtc > now)
            .OrderByDescending(batch => batch.CreatedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);

        var parsed = ParseWorkbook(bytes);
        if (parsed.Data.Articles.Count == 0)
            throw new ArticleImportValidationException(
                "no_article_rows", "La hoja ARTICULOS no contiene registros para analizar.");

        var analysis = await AnalyzeReferencesAsync(
            parsed.Data,
            parsed.ParseIssuesByRow,
            parsed.GlobalDiagnostics,
            inventoryId,
            companyId,
            userId,
            canManageMasterCatalog,
            cancellationToken);

        var createdAt = now;
        var batch = duplicate ?? new ImportBatch { Id = Guid.NewGuid() };
        batch.Module = ArticleExcelSchema.Module;
        batch.SchemaVersion = ArticleExcelSchema.Version;
        batch.OriginalFileName = safeFileName.Length > 255 ? safeFileName[^255..] : safeFileName;
        batch.FileHashSha256 = fileHash;
        batch.Status = ImportBatchStatuses.PendingReview;
        batch.CompanyId = companyId;
        batch.InventoryId = inventoryId;
        batch.UserId = userId;
        batch.TotalArticleRows = analysis.Snapshot.Summary.TotalArticles;
        batch.TotalSeriesRows = analysis.Snapshot.Summary.TotalSeries;
        batch.ReadyRows = analysis.Snapshot.Summary.ReadyRows;
        batch.ReviewRows = analysis.Snapshot.Summary.ReviewRows;
        batch.BlockedRows = analysis.Snapshot.Summary.BlockedRows;
        batch.InvalidRows = analysis.Snapshot.Summary.InvalidRows;
        batch.NormalizedDataJson = JsonSerializer.Serialize(parsed.Data, JsonOptions);
        batch.PreviewJson = JsonSerializer.Serialize(analysis.Snapshot, JsonOptions);
        batch.CreatedAtUtc = createdAt;
        batch.ExpiresAtUtc = createdAt.Add(BatchLifetime);

        if (duplicate is null)
            db.ImportBatches.Add(batch);

        await db.SaveChangesAsync(cancellationToken);

        return BuildPage(batch, analysis.Snapshot, page, pageSize, reusedExistingBatch: duplicate is not null);
    }

    public async Task<ArticleImportPreviewPage?> GetPreviewAsync(
        Guid batchId,
        int companyId,
        int userId,
        bool isDeveloper,
        int page = 1,
        int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        var batch = await db.ImportBatches.FirstOrDefaultAsync(item =>
            item.Id == batchId &&
            item.CompanyId == companyId &&
            item.UserId == userId &&
            item.Module == ArticleExcelSchema.Module,
            cancellationToken);

        if (batch is null || batch.Status == ImportBatchStatuses.Cancelled)
            return null;

        if (!await CanWriteInventoryAsync(
            batch.InventoryId, companyId, userId, isDeveloper, cancellationToken))
            return null;

        if (batch.ExpiresAtUtc <= DateTime.UtcNow)
        {
            if (batch.Status == ImportBatchStatuses.PendingReview)
            {
                batch.Status = ImportBatchStatuses.Expired;
                await db.SaveChangesAsync(cancellationToken);
            }

            throw new ArticleImportValidationException(
                "batch_expired", "La vista previa venció. Descarga una plantilla actualizada y vuelve a cargar el archivo.");
        }

        if (batch.Status != ImportBatchStatuses.PendingReview)
            return null;

        var snapshot = DeserializeSnapshot(batch.PreviewJson);
        return BuildPage(batch, snapshot, page, pageSize, reusedExistingBatch: false);
    }

    public async Task<ArticleImportPreviewPage?> SaveResolutionsAsync(
        Guid batchId,
        int companyId,
        int userId,
        bool isDeveloper,
        bool canManageMasterCatalog,
        SaveArticleImportResolutionsRequest request,
        int page = 1,
        int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Resolutions is null || request.Resolutions.Count == 0)
            throw new ArticleImportValidationException(
                "resolutions_required", "No se recibieron decisiones para guardar.");
        if (request.Resolutions.Count > 10_000)
            throw new ArticleImportValidationException(
                "too_many_resolutions", "El lote supera el límite de decisiones de resolución.");

        var batch = await db.ImportBatches.FirstOrDefaultAsync(item =>
            item.Id == batchId &&
            item.CompanyId == companyId &&
            item.UserId == userId &&
            item.Module == ArticleExcelSchema.Module,
            cancellationToken);

        if (batch is null || batch.Status != ImportBatchStatuses.PendingReview)
            return null;

        if (!await CanWriteInventoryAsync(
            batch.InventoryId, companyId, userId, isDeveloper, cancellationToken))
            return null;

        if (batch.ExpiresAtUtc <= DateTime.UtcNow)
        {
            batch.Status = ImportBatchStatuses.Expired;
            await db.SaveChangesAsync(cancellationToken);
            throw new ArticleImportValidationException(
                "batch_expired", "La vista previa venció. Vuelve a cargar el archivo.");
        }

        var snapshot = DeserializeSnapshot(batch.PreviewJson);
        var normalizedData = JsonSerializer.Deserialize<ArticleImportWorkbookData>(
            batch.NormalizedDataJson, JsonOptions)
            ?? throw new ArticleImportValidationException(
                "batch_data_invalid", "Los datos normalizados del lote están dañados.");
        var masterInventoryId = await inventoryScope.GetActiveMasterInventoryIdAsync(companyId, cancellationToken) ?? 0;
        var updatedRows = snapshot.Rows.ToList();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var persisted = snapshot.Resolutions
            .GroupBy(item => ResolutionKey(item.RowNumber, item.ReferenceType, item.SubmittedValue), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);

        foreach (var selection in request.Resolutions
                     .OrderBy(item => item.RowNumber)
                     .ThenBy(item => item.ReferenceType == "category" ? 0 : 1))
        {
            var key = ResolutionKey(selection.RowNumber, selection.ReferenceType, selection.SubmittedValue);
            if (!seenKeys.Add(key))
                throw new ArticleImportValidationException(
                    "duplicate_resolution", "El mismo campo de la misma fila aparece más de una vez en la solicitud.");

            var rowIndex = updatedRows.FindIndex(row => row.RowNumber == selection.RowNumber);
            if (rowIndex < 0)
                throw new ArticleImportValidationException(
                    "row_not_found", $"No existe la fila {selection.RowNumber} en el lote.");

            var row = updatedRows[rowIndex];
            var references = row.References.ToList();
            var matchingIndexes = Enumerable.Range(0, references.Count)
                .Where(index =>
                    string.Equals(references[index].ReferenceType, selection.ReferenceType, StringComparison.Ordinal) &&
                    string.Equals(
                        CatalogNames.Key(references[index].SubmittedValue),
                        CatalogNames.Key(selection.SubmittedValue),
                        StringComparison.Ordinal))
                .ToArray();

            if (matchingIndexes.Length == 0)
                throw new ArticleImportValidationException(
                    "reference_not_found",
                    $"La referencia «{selection.SubmittedValue}» no pertenece al campo {selection.ReferenceType} de la fila {selection.RowNumber}.");

            var referenceIndex = matchingIndexes[0];
            var reference = references[referenceIndex];
            if (reference.Status == "existing")
                throw new ArticleImportValidationException(
                    "reference_already_resolved", "La referencia ya está vinculada a un registro existente.");

            string? matchedValue;
            int? resolvedId = null;
            int? templateId = null;
            string? categoryCreationMode = null;
            string? trackingMode = reference.TrackingMode;
            bool? isReturnable = null;
            string status;

            if (string.Equals(selection.Action, "select_existing", StringComparison.Ordinal))
            {
                if (!selection.SelectedId.HasValue)
                    throw new ArticleImportValidationException(
                        "selected_id_required", "Selecciona un registro existente.");

                var candidate = reference.Candidates?.FirstOrDefault(item => item.Id == selection.SelectedId.Value);
                if (candidate is null)
                    throw new ArticleImportValidationException(
                        "candidate_not_allowed", "El registro seleccionado no forma parte de las opciones de esta referencia.");

                if (!await IsValidExistingCandidateAsync(
                    selection.ReferenceType,
                    selection.SelectedId.Value,
                    row,
                    companyId,
                    batch.InventoryId,
                    masterInventoryId,
                    cancellationToken))
                    throw new ArticleImportValidationException(
                        "candidate_no_longer_available",
                        "El registro seleccionado ya no está disponible o dejó de pertenecer al contexto esperado. Actualiza la vista previa.");

                status = "resolved_existing";
                resolvedId = candidate.Id;
                matchedValue = candidate.DisplayValue;
            }
            else if (string.Equals(selection.Action, "create_new", StringComparison.Ordinal))
            {
                if (!canManageMasterCatalog)
                    throw new ArticleImportValidationException(
                        "manage_catalog_permission_required",
                        "No tienes permiso para proponer nuevos registros en el catálogo maestro.");

                if (selection.ReferenceType is not ("category" or "brand" or "status" or "condition" or "location" or "series.status"))
                    throw new ArticleImportValidationException(
                        "reference_creation_not_supported",
                        "Este tipo de referencia debe registrarse desde su módulo correspondiente.");

                if (selection.ReferenceType == "category")
                {
                    if (selection.CategoryCreationMode == "template" || selection.TemplateId.HasValue)
                    {
                        if (!selection.TemplateId.HasValue)
                            throw new ArticleImportValidationException(
                                "category_template_required",
                                "Selecciona una categoría modelo para copiar su configuración.");

                        var templatePool = reference.TemplateCandidates ?? reference.Candidates;
                        var template = templatePool?.FirstOrDefault(item => item.Id == selection.TemplateId.Value);
                        if (template is null || !await IsValidCategoryTemplateAsync(
                            selection.TemplateId.Value, companyId, masterInventoryId, cancellationToken))
                            throw new ArticleImportValidationException(
                                "category_template_not_available",
                                "La categoría modelo ya no está disponible. Actualiza la vista previa.");

                        var templateCategory = await db.Categories.AsNoTracking().FirstOrDefaultAsync(category =>
                            category.Id == template.Id &&
                            category.CompanyId == companyId &&
                            category.InventoryId == masterInventoryId &&
                            category.ParentCategoryId.HasValue &&
                            category.IsActive,
                            cancellationToken);
                        if (templateCategory is null)
                            throw new ArticleImportValidationException(
                                "category_template_not_available",
                                "La categoría modelo ya no está disponible. Actualiza la vista previa.");

                        templateId = template.Id;
                        categoryCreationMode = "template";
                        trackingMode = templateCategory.TrackingMode;
                        isReturnable = templateCategory.IsReturnable;
                        matchedValue = template.DisplayValue;
                    }
                    else
                    {
                        if (!IsSupportedTrackingMode(reference.TrackingMode))
                            throw new ArticleImportValidationException(
                                "category_tracking_not_inferable",
                                "No se pudo deducir el seguimiento. Revisa el stock y las series de todos los artículos que utilizan esta categoría.");

                        categoryCreationMode = "scratch";
                        isReturnable = selection.IsReturnable ?? false;
                        matchedValue = TrackingLabel(ParseTrackingMode(reference.TrackingMode));
                    }
                }
                else if (selection.ReferenceType == "brand")
                {
                    var categoryReference = row.References.FirstOrDefault(item => item.ReferenceType == "category");
                    var categoryResolved = categoryReference is not null &&
                        (categoryReference.Status is "existing" or "resolved_existing" or "approved_new");
                    if (!categoryResolved)
                        throw new ArticleImportValidationException(
                            "category_must_be_resolved_first",
                            "Primero debes resolver la categoría del artículo.");

                    if (categoryReference!.Status is "existing" or "resolved_existing")
                    {
                        var categoryIsMaster = await db.Categories.AsNoTracking().AnyAsync(category =>
                            category.Id == categoryReference.ResolvedId &&
                            category.CompanyId == companyId &&
                            category.IsActive &&
                            category.InventoryId == masterInventoryId,
                            cancellationToken);
                        if (!categoryIsMaster)
                            throw new ArticleImportValidationException(
                                "brand_requires_master_category",
                                "Las marcas nuevas solo pueden registrarse en categorías del catálogo maestro.");
                    }

                    matchedValue = selection.SubmittedValue;
                }
                else
                {
                    matchedValue = selection.SubmittedValue;
                }

                status = "approved_new";
            }
            else
            {
                throw new ArticleImportValidationException(
                    "invalid_resolution_action", "La acción debe ser select_existing o create_new.");
            }

            foreach (var matchingIndex in matchingIndexes)
            {
                references[matchingIndex] = references[matchingIndex] with
                {
                    Status = status,
                    ResolvedId = resolvedId,
                    MatchedValue = matchedValue,
                    ResolutionAction = selection.Action,
                    TemplateId = templateId,
                    CategoryCreationMode = categoryCreationMode,
                    TrackingMode = trackingMode,
                    IsReturnable = isReturnable
                };
            }

            var issues = row.Issues.Where(issue =>
                !IsResolutionIssueForField(issue, selection.ReferenceType)).ToArray();
            var updatedRow = row with
            {
                References = references,
                Issues = issues,
                Status = DetermineRowStatus(issues)
            };
            updatedRows[rowIndex] = updatedRow;
            persisted[key] = selection with
            {
                SubmittedValue = reference.SubmittedValue,
                TemplateId = templateId,
                CategoryCreationMode = categoryCreationMode,
                IsReturnable = isReturnable
            };
        }

        await RefreshWaitingBrandReferencesAsync(
            updatedRows, normalizedData, companyId, canManageMasterCatalog, cancellationToken);

        var summary = new ArticleImportSummary(
            TotalArticles: updatedRows.Count,
            TotalSeries: snapshot.Summary.TotalSeries,
            ReadyRows: updatedRows.Count(row => row.Status == "ready"),
            ReviewRows: updatedRows.Count(row => row.Status == "needs_review"),
            BlockedRows: updatedRows.Count(row => row.Status == "blocked"),
            InvalidRows: updatedRows.Count(row => row.Status == "invalid"),
            WarningCount: updatedRows.Sum(row => row.Issues.Count(issue => issue.Severity == "warning")),
            ErrorCount: updatedRows.Sum(row => row.Issues.Count(issue => issue.Severity == "error")) +
                        snapshot.GlobalDiagnostics.Count(issue => issue.Severity == "error"));

        var updatedSnapshot = new ArticleImportBatchSnapshot
        {
            CanManageMasterCatalog = canManageMasterCatalog,
            Resolutions = persisted.Values.OrderBy(item => item.RowNumber)
                .ThenBy(item => item.ReferenceType, StringComparer.Ordinal)
                .ThenBy(item => item.SubmittedValue, StringComparer.Ordinal)
                .ToList(),
            Summary = summary,
            Rows = updatedRows,
            GlobalDiagnostics = snapshot.GlobalDiagnostics
        };

        batch.ReadyRows = summary.ReadyRows;
        batch.ReviewRows = summary.ReviewRows;
        batch.BlockedRows = summary.BlockedRows;
        batch.InvalidRows = summary.InvalidRows;
        batch.PreviewJson = JsonSerializer.Serialize(updatedSnapshot, JsonOptions);
        await db.SaveChangesAsync(cancellationToken);

        return BuildPage(batch, updatedSnapshot, page, pageSize, reusedExistingBatch: false);
    }

    public async Task<bool> CancelAsync(
        Guid batchId,
        int companyId,
        int userId,
        CancellationToken cancellationToken = default)
    {
        var batch = await db.ImportBatches.FirstOrDefaultAsync(item =>
            item.Id == batchId &&
            item.CompanyId == companyId &&
            item.UserId == userId &&
            item.Module == ArticleExcelSchema.Module,
            cancellationToken);

        if (batch is null || batch.Status != ImportBatchStatuses.PendingReview)
            return false;

        batch.Status = ImportBatchStatuses.Cancelled;
        batch.CancelledAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    private async Task<bool> CanWriteInventoryAsync(
        int inventoryId,
        int companyId,
        int userId,
        bool isDeveloper,
        CancellationToken cancellationToken)
    {
        if (inventoryId <= 0 || companyId <= 0 || userId <= 0)
            return false;

        var exists = await db.Inventories.AsNoTracking().AnyAsync(inventory =>
            inventory.Id == inventoryId &&
            inventory.CompanyId == companyId &&
            inventory.IsActive &&
            !inventory.IsMaster,
            cancellationToken);
        if (!exists) return false;

        return await inventoryScope
            .GetAccessibleInventoryIds(companyId, userId, isDeveloper, requireWrite: true)
            .AnyAsync(id => id == inventoryId, cancellationToken);
    }

    private static ParsedWorkbook ParseWorkbook(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var workbook = new XLWorkbook(stream);

            if (!HasWorksheet(workbook, ExcelWorkbookBuilder.ControlSheetName) ||
                !HasWorksheet(workbook, ExcelWorkbookBuilder.CatalogsSheetName))
                throw new ArticleImportValidationException(
                    "invalid_workbook_structure",
                    "El archivo debe conservar las hojas INSTRUCCIONES, CATALOGOS y CONTROL de la plantilla OmniStock.");

            var control = workbook.Worksheet(ExcelWorkbookBuilder.ControlSheetName);
            var version = control.Cell("B2").GetString().Trim();
            var module = control.Cell("B3").GetString().Trim();

            if (!string.Equals(module, ArticleExcelSchema.Module, StringComparison.Ordinal))
                throw new ArticleImportValidationException(
                    "module_mismatch", "El archivo no corresponde al módulo de artículos.");
            if (!string.Equals(version, ArticleExcelSchema.Version, StringComparison.Ordinal))
                throw new ArticleImportValidationException(
                    "schema_version_mismatch",
                    $"La versión de la plantilla ({version}) no coincide con la versión admitida ({ArticleExcelSchema.Version}). Descarga una nueva plantilla.");

            if (!HasWorksheet(workbook, ArticleExcelSchema.ArticlesSheetName) ||
                !HasWorksheet(workbook, ArticleExcelSchema.SeriesSheetName))
                throw new ArticleImportValidationException(
                    "missing_data_sheet", "Falta la hoja ARTICULOS o SERIES.");

            var articleSheet = workbook.Worksheet(ArticleExcelSchema.ArticlesSheetName);
            var seriesSheet = workbook.Worksheet(ArticleExcelSchema.SeriesSheetName);
            ValidateHeaders(articleSheet, ArticleExcelSchema.ArticleHeaders, ArticleExcelSchema.ArticlesSheetName);
            ValidateHeaders(seriesSheet, ArticleExcelSchema.SeriesHeaders, ArticleExcelSchema.SeriesSheetName);

            var globalDiagnostics = new List<ArticleImportDiagnostic>();
            var parseIssues = new Dictionary<int, List<ArticleImportDiagnostic>>();
            var articles = ReadArticleRows(articleSheet, parseIssues);
            var series = ReadSeriesRows(seriesSheet, globalDiagnostics);

            if (articles.Count > MaximumArticleRows)
                throw new ArticleImportValidationException(
                    "too_many_articles", $"El archivo supera el límite de {MaximumArticleRows:N0} artículos.");
            if (series.Count > MaximumSeriesRows)
                throw new ArticleImportValidationException(
                    "too_many_series", $"El archivo supera el límite de {MaximumSeriesRows:N0} números de serie.");

            return new ParsedWorkbook(
                new ArticleImportWorkbookData { Articles = articles, Series = series },
                parseIssues,
                globalDiagnostics);
        }
        catch (ArticleImportValidationException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ArticleImportValidationException(
                "unreadable_workbook",
                "No se pudo leer el libro Excel. Comprueba que sea un .xlsx válido y que no esté dañado.");
        }
    }

    private static bool HasWorksheet(XLWorkbook workbook, string name) =>
        workbook.Worksheets.Any(sheet =>
            string.Equals(sheet.Name, name, StringComparison.OrdinalIgnoreCase));

    private static void ValidateHeaders(
        IXLWorksheet worksheet,
        IReadOnlyList<string> expectedHeaders,
        string sheetName)
    {
        for (var column = 1; column <= expectedHeaders.Count; column++)
        {
            var actual = worksheet.Cell(1, column).GetString().Trim();
            if (!string.Equals(actual, expectedHeaders[column - 1], StringComparison.Ordinal))
            {
                throw new ArticleImportValidationException(
                    "header_mismatch",
                    $"La columna {column} de {sheetName} debe llamarse «{expectedHeaders[column - 1]}». No cambies el orden ni los encabezados de la plantilla.");
            }
        }
    }

    private static List<ArticleImportArticleData> ReadArticleRows(
        IXLWorksheet worksheet,
        IDictionary<int, List<ArticleImportDiagnostic>> parseIssues)
    {
        var rows = new List<ArticleImportArticleData>();
        var lastRow = worksheet.LastRowUsed()?.RowNumber() ?? 1;
        if (lastRow > MaximumArticleRows + 1)
            throw new ArticleImportValidationException(
                "too_many_articles", $"La hoja ARTICULOS supera el límite de {MaximumArticleRows:N0} filas.");

        for (var rowNumber = 2; rowNumber <= lastRow; rowNumber++)
        {
            if (IsBlankRow(worksheet, rowNumber, ArticleExcelSchema.ArticleHeaders.Length))
                continue;

            var issues = new List<ArticleImportDiagnostic>();
            var stock = ReadStock(worksheet.Cell(rowNumber, 8), rowNumber, issues, out var stockHasDecimalSeparator);
            var row = new ArticleImportArticleData
            {
                RowNumber = rowNumber,
                Code = ReadText(worksheet.Cell(rowNumber, 1), "code", rowNumber, issues, required: true, mustBeText: true),
                Barcode = ReadText(worksheet.Cell(rowNumber, 2), "barcode", rowNumber, issues, mustBeText: true),
                Name = ReadText(worksheet.Cell(rowNumber, 3), "name", rowNumber, issues, required: true),
                Model = ReadText(worksheet.Cell(rowNumber, 4), "model", rowNumber, issues, required: true),
                CategoryPath = ReadText(worksheet.Cell(rowNumber, 5), "category", rowNumber, issues, required: true),
                BrandName = ReadText(worksheet.Cell(rowNumber, 6), "brand", rowNumber, issues, required: true),
                Presentation = ReadText(worksheet.Cell(rowNumber, 7), "presentation", rowNumber, issues),
                Stock = stock,
                StockHasDecimalSeparator = stockHasDecimalSeparator,
                AcquisitionUnit = ReadText(worksheet.Cell(rowNumber, 9), "acquisitionUnit", rowNumber, issues, required: true),
                SaleUnit = ReadText(worksheet.Cell(rowNumber, 10), "saleUnit", rowNumber, issues, required: true),
                ConversionFactor = ReadDecimal(worksheet.Cell(rowNumber, 11), "conversionFactor", rowNumber, issues, required: true),
                AcquisitionPrice = ReadDecimal(worksheet.Cell(rowNumber, 12), "acquisitionPrice", rowNumber, issues),
                AcquisitionCurrency = ReadText(worksheet.Cell(rowNumber, 13), "acquisitionCurrency", rowNumber, issues),
                SalePrice = ReadDecimal(worksheet.Cell(rowNumber, 14), "salePrice", rowNumber, issues),
                SaleCurrency = ReadText(worksheet.Cell(rowNumber, 15), "saleCurrency", rowNumber, issues),
                SupplierRuc = ReadText(worksheet.Cell(rowNumber, 16), "supplierRuc", rowNumber, issues, mustBeText: true),
                StatusName = ReadText(worksheet.Cell(rowNumber, 17), "status", rowNumber, issues),
                ConditionName = ReadText(worksheet.Cell(rowNumber, 18), "condition", rowNumber, issues),
                LocationName = ReadText(worksheet.Cell(rowNumber, 19), "location", rowNumber, issues),
                AcquisitionDate = ReadDate(worksheet.Cell(rowNumber, 20), "acquisitionDate", rowNumber, issues),
                WarrantyEndDate = ReadDate(worksheet.Cell(rowNumber, 21), "warrantyEndDate", rowNumber, issues),
                UsefulLifeMonths = ReadInteger(worksheet.Cell(rowNumber, 22), "usefulLifeMonths", rowNumber, issues),
                FixedAsset = ReadText(worksheet.Cell(rowNumber, 23), "fixedAsset", rowNumber, issues),
                Observation = ReadText(worksheet.Cell(rowNumber, 24), "observation", rowNumber, issues),
                Attributes = Enumerable.Range(25, 6)
                    .Select(column => ReadText(
                        worksheet.Cell(rowNumber, column),
                        $"attr{column - 24}",
                        rowNumber,
                        issues))
                    .ToArray(),
                TrackingLabel = ReadText(worksheet.Cell(rowNumber, 31), "tracking", rowNumber, issues)
            };

            if (row.Code is { Length: > 100 })
                AddIssue(issues, "error", "code_too_long", "code", "El código no puede superar 100 caracteres.", rowNumber);
            if (row.Name is { Length: > 250 })
                AddIssue(issues, "error", "name_too_long", "name", "El nombre no puede superar 250 caracteres.", rowNumber);
            if (row.Model is { Length: > 150 })
                AddIssue(issues, "error", "model_too_long", "model", "El modelo no puede superar 150 caracteres.", rowNumber);
            if (row.SupplierRuc is not null && !IsValidRuc(row.SupplierRuc))
                AddIssue(issues, "error", "invalid_ruc", "supplierRuc", "El RUC debe contener exactamente 11 dígitos.", rowNumber);
            if (row.Stock is < 0)
                AddIssue(issues, "error", "negative_stock", "stock", "El stock no puede ser negativo.", rowNumber);
            if (row.ConversionFactor is <= 0)
                AddIssue(issues, "error", "invalid_conversion_factor", "conversionFactor", "El factor de conversión debe ser mayor que cero.", rowNumber);
            if (row.AcquisitionPrice is < 0 || row.SalePrice is < 0)
                AddIssue(issues, "error", "negative_price", "price", "Los precios no pueden ser negativos.", rowNumber);
            if (row.UsefulLifeMonths is <= 0)
                AddIssue(issues, "error", "invalid_useful_life", "usefulLifeMonths", "La vida útil debe ser un número entero positivo.", rowNumber);

            if (issues.Count > 0)
                parseIssues[rowNumber] = issues;
            rows.Add(row);
        }

        return rows;
    }

    private static List<ArticleImportSeriesData> ReadSeriesRows(
        IXLWorksheet worksheet,
        List<ArticleImportDiagnostic> globalDiagnostics)
    {
        var rows = new List<ArticleImportSeriesData>();
        var lastRow = worksheet.LastRowUsed()?.RowNumber() ?? 1;
        if (lastRow > MaximumSeriesRows + 1)
            throw new ArticleImportValidationException(
                "too_many_series", $"La hoja SERIES supera el límite de {MaximumSeriesRows:N0} filas.");

        for (var rowNumber = 2; rowNumber <= lastRow; rowNumber++)
        {
            if (IsBlankRow(worksheet, rowNumber, ArticleExcelSchema.SeriesHeaders.Length))
                continue;

            var code = ReadText(worksheet.Cell(rowNumber, 1), "series.articleCode", rowNumber, globalDiagnostics, required: true, mustBeText: true);
            var serial = ReadText(worksheet.Cell(rowNumber, 2), "series.serialNumber", rowNumber, globalDiagnostics, required: true, mustBeText: true);
            var attributes = Enumerable.Range(3, 6)
                .Select(column => ReadText(worksheet.Cell(rowNumber, column), $"series.attr{column - 2}", rowNumber, globalDiagnostics))
                .ToArray();
            var status = ReadText(worksheet.Cell(rowNumber, 9), "series.status", rowNumber, globalDiagnostics);

            rows.Add(new ArticleImportSeriesData
            {
                RowNumber = rowNumber,
                ArticleCode = code,
                SerialNumber = serial,
                Attributes = attributes,
                StatusName = status
            });
        }

        return rows;
    }

    private async Task<AnalysisResult> AnalyzeReferencesAsync(
        ArticleImportWorkbookData data,
        IReadOnlyDictionary<int, List<ArticleImportDiagnostic>> parseIssuesByRow,
        List<ArticleImportDiagnostic> globalDiagnostics,
        int inventoryId,
        int companyId,
        int userId,
        bool canManageMasterCatalog,
        CancellationToken cancellationToken)
    {
        var masterInventoryId = await inventoryScope.GetActiveMasterInventoryIdAsync(companyId, cancellationToken) ?? 0;

        var categories = await db.Categories.AsNoTracking()
            .Where(category => category.CompanyId == companyId &&
                (category.InventoryId == inventoryId || (masterInventoryId > 0 && category.InventoryId == masterInventoryId)))
            .ToListAsync(cancellationToken);
        var selectableCategories = categories.Where(category => category.ParentCategoryId.HasValue).ToList();
        var brands = await db.Brands.AsNoTracking()
            .Where(brand => brand.CompanyId == companyId)
            .ToListAsync(cancellationToken);
        var suppliers = await db.Suppliers.AsNoTracking()
            .Where(supplier => supplier.CompanyId == companyId && supplier.IsActive)
            .ToListAsync(cancellationToken);
        var parameters = await db.Parameters.AsNoTracking()
            .Where(parameter => parameter.CompanyId == companyId &&
                (parameter.InventoryId == 0 || (masterInventoryId > 0 && parameter.InventoryId == masterInventoryId)))
            .ToListAsync(cancellationToken);
        var units = await db.MeasurementUnits.AsNoTracking().ToListAsync(cancellationToken);
        var categoryUnits = await db.CategoryMeasurementUnits.AsNoTracking()
            .Where(item => item.CompanyId == companyId)
            .ToListAsync(cancellationToken);
        var existingCodes = await db.Articles.AsNoTracking()
            .Where(article => article.CompanyId == companyId && article.InventoryId == inventoryId && article.IsActive)
            .Select(article => article.Code)
            .ToListAsync(cancellationToken);

        var categoryPaths = BuildCategoryPaths(categories);
        var activeCategoriesByPath = selectableCategories.Where(item => item.IsActive)
            .GroupBy(item => CatalogNames.Key(categoryPaths.GetValueOrDefault(item.Id, item.Name)))
            .ToDictionary(group => group.Key, group => group.ToList());
        var inactiveCategoriesByPath = selectableCategories.Where(item => !item.IsActive)
            .GroupBy(item => CatalogNames.Key(categoryPaths.GetValueOrDefault(item.Id, item.Name)))
            .ToDictionary(group => group.Key, group => group.ToList());

        var unitsByName = units
            .GroupBy(unit => CatalogNames.Key(unit.UnitName))
            .ToDictionary(group => group.Key, group => group.First());

        var parametersByTypeAndName = parameters
            .GroupBy(item => $"{NormalizeParameterType(item.ParameterType)}|{CatalogNames.Key(item.Name)}")
            .ToDictionary(group => group.Key, group => group.ToList());

        var existingCodeKeys = existingCodes.Select(CatalogNames.Key).ToHashSet(StringComparer.Ordinal);
        var batchCodeGroups = data.Articles
            .Where(row => !string.IsNullOrWhiteSpace(row.Code))
            .GroupBy(row => CatalogNames.Key(row.Code))
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);

        var seriesByCode = data.Series
            .Where(item => !string.IsNullOrWhiteSpace(item.ArticleCode))
            .GroupBy(item => CatalogNames.Key(item.ArticleCode))
            .ToDictionary(group => group.Key, group => group.ToList());
        var trackingByCategoryPath = InferCategoryTrackingModes(data.Articles, seriesByCode);

        var articleCodes = data.Articles
            .Where(row => !string.IsNullOrWhiteSpace(row.Code))
            .Select(row => CatalogNames.Key(row.Code))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var series in data.Series.Where(item =>
                     !string.IsNullOrWhiteSpace(item.ArticleCode) &&
                     !articleCodes.Contains(CatalogNames.Key(item.ArticleCode))))
        {
            globalDiagnostics.Add(new ArticleImportDiagnostic(
                "error", "series_article_not_found", "series.articleCode",
                $"El código «{series.ArticleCode}» de SERIES no existe en ARTICULOS.",
                series.RowNumber));
        }

        var serialsInWorkbook = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var previewRows = new List<ArticleImportPreviewRow>(data.Articles.Count);

        foreach (var row in data.Articles)
        {
            var issues = parseIssuesByRow.TryGetValue(row.RowNumber, out var initialIssues)
                ? new List<ArticleImportDiagnostic>(initialIssues)
                : [];
            var references = new List<ArticleImportReferencePreview>();

            var codeKey = CatalogNames.Key(row.Code);
            if (string.IsNullOrWhiteSpace(row.Code))
                AddIssue(issues, "error", "required_code", "code", "El código es obligatorio.", row.RowNumber);
            else
            {
                if (existingCodeKeys.Contains(codeKey))
                    AddIssue(issues, "error", "duplicate_code", "code",
                        $"El código «{row.Code}» ya existe en este inventario.", row.RowNumber);
                if (batchCodeGroups.Contains(codeKey))
                    AddIssue(issues, "error", "duplicate_code_in_file", "code",
                        $"El código «{row.Code}» aparece más de una vez en el archivo.", row.RowNumber);
            }

            if (string.IsNullOrWhiteSpace(row.Name))
                AddIssue(issues, "error", "required_name", "name", "El nombre es obligatorio.", row.RowNumber);
            if (string.IsNullOrWhiteSpace(row.Model))
                AddIssue(issues, "error", "required_model", "model", "El modelo es obligatorio. Cuando no exista, escribe «Sin modelo».", row.RowNumber);

            Category? category = null;
            if (!string.IsNullOrWhiteSpace(row.CategoryPath))
            {
                var key = CatalogNames.Key(row.CategoryPath);
                if (activeCategoriesByPath.TryGetValue(key, out var exactCategories))
                {
                    if (exactCategories.Count == 1)
                    {
                        category = exactCategories[0];
                        references.Add(ExistingReference("category", row.CategoryPath!, category.Id, categoryPaths[category.Id]));
                    }
                    else
                    {
                        references.Add(new ArticleImportReferencePreview(
                            "category", row.CategoryPath!, "ambiguous", null, null,
                            exactCategories.Select(item => categoryPaths.GetValueOrDefault(item.Id, item.Name)).ToArray(),
                            exactCategories.Select(item => new ArticleImportReferenceCandidate(
                                item.Id, categoryPaths.GetValueOrDefault(item.Id, item.Name))).ToArray()));
                        AddIssue(issues, "warning", "ambiguous_category", "category",
                            "Hay más de una categoría coincidente. Debes elegir la correcta.", row.RowNumber);
                    }
                }
                else if (inactiveCategoriesByPath.ContainsKey(key))
                {
                    references.Add(new ArticleImportReferencePreview(
                        "category", row.CategoryPath!, "inactive", null, null, []));
                    AddIssue(issues, "blocking", "inactive_category", "category",
                        "La categoría existe, pero está inactiva. Actívala o selecciona otra.", row.RowNumber);
                }
                else
                {
                    var candidateCategories = selectableCategories.Where(item => item.IsActive).ToList();
                    var trackingInference = trackingByCategoryPath.GetValueOrDefault(key);
                    var inferredTrackingMode = trackingInference?.Mode is TrackingMode inferredMode
                        ? ((int)inferredMode).ToString(CultureInfo.InvariantCulture)
                        : null;
                    if (trackingInference?.Mode is null)
                        AddIssue(issues, "error", "category_tracking_not_inferable", "category",
                            trackingInference?.Error ?? "No se pudo deducir el seguimiento de esta categoría. Revisa el stock y las series.", row.RowNumber);

                    var similarCategories = candidateCategories
                        .Where(item => CatalogNames.Similar(
                            categoryPaths.GetValueOrDefault(item.Id, item.Name), row.CategoryPath!))
                        .Take(5)
                        .ToList();
                    var candidates = similarCategories
                        .Select(item => categoryPaths.GetValueOrDefault(item.Id, item.Name))
                        .ToArray();
                    var candidateOptions = (similarCategories.Count > 0 ? similarCategories : candidateCategories.Take(100))
                        .Select(item => new ArticleImportReferenceCandidate(
                            item.Id, categoryPaths.GetValueOrDefault(item.Id, item.Name)))
                        .ToArray();
                    var masterTemplateCandidates = candidateCategories
                        .Where(item => masterInventoryId > 0 && item.InventoryId == masterInventoryId)
                        .Take(100)
                        .Select(item => new ArticleImportReferenceCandidate(
                            item.Id, categoryPaths.GetValueOrDefault(item.Id, item.Name)))
                        .ToArray();

                    if (candidates.Length > 0)
                    {
                        references.Add(new ArticleImportReferencePreview(
                            "category", row.CategoryPath!, "similar", null, null, candidates, candidateOptions,
                            TemplateCandidates: masterTemplateCandidates,
                            TrackingMode: inferredTrackingMode));
                        AddIssue(issues, "warning", "similar_category", "category",
                            "Hay categorías con nombres similares. No se asociará ninguna automáticamente.", row.RowNumber);
                    }
                    else if (canManageMasterCatalog)
                    {
                        references.Add(new ArticleImportReferencePreview(
                            "category", row.CategoryPath!, "requires_configuration", null, null, [],
                            candidateOptions,
                            TemplateCandidates: masterTemplateCandidates,
                            TrackingMode: inferredTrackingMode));
                        AddIssue(issues, "blocking", "category_template_required", "category",
                            "La categoría no existe. Puedes crear su jerarquía desde cero; OmniStock deduce el seguimiento a partir del stock y de las series, o puedes copiar una categoría modelo.", row.RowNumber);
                    }
                    else
                    {
                        references.Add(new ArticleImportReferencePreview(
                            "category", row.CategoryPath!, "permission_required", null, null, [],
                            candidateOptions,
                            TemplateCandidates: masterTemplateCandidates,
                            TrackingMode: inferredTrackingMode));
                        AddIssue(issues, "blocking", "manage_catalog_permission_required", "category",
                            "No tienes permiso para proponer una categoría nueva.", row.RowNumber);
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(row.BrandName))
                AddIssue(issues, "error", "required_brand", "brand", "La marca es obligatoria.", row.RowNumber);
            else if (category is null)
            {
                references.Add(new ArticleImportReferencePreview(
                    "brand", row.BrandName, "waiting_for_category", null, null, []));
            }
            else
            {
                var categoryBrands = brands.Where(brand =>
                    brand.CompanyId == companyId &&
                    brand.CategoryId == category.Id &&
                    brand.IsActive).ToList();
                var exactBrand = categoryBrands.FirstOrDefault(brand =>
                    CatalogNames.Key(brand.Name) == CatalogNames.Key(row.BrandName));
                if (exactBrand is not null)
                {
                    references.Add(ExistingReference("brand", row.BrandName, exactBrand.Id, exactBrand.Name));
                }
                else
                {
                    var similarBrandItems = categoryBrands
                        .Where(brand => CatalogNames.Similar(brand.Name, row.BrandName))
                        .Take(5)
                        .ToList();
                    var similarBrands = similarBrandItems.Select(brand => brand.Name).ToArray();
                    var brandOptions = (similarBrandItems.Count > 0 ? similarBrandItems : categoryBrands.Take(100))
                        .Select(brand => new ArticleImportReferenceCandidate(
                            brand.Id, brand.Name, categoryPaths.GetValueOrDefault(category.Id, category.Name)))
                        .ToArray();

                    if (similarBrands.Length > 0)
                    {
                        references.Add(new ArticleImportReferencePreview(
                            "brand", row.BrandName, "similar", null, null, similarBrands, brandOptions));
                        AddIssue(issues, "warning", "similar_brand", "brand",
                            "Hay marcas similares para esta categoría. Debes seleccionar una o confirmar la propuesta.", row.RowNumber);
                    }
                    else if (canManageMasterCatalog)
                    {
                        references.Add(new ArticleImportReferencePreview(
                            "brand", row.BrandName, "new_proposal", null, null, [], brandOptions));
                        AddIssue(issues, "warning", "new_brand_proposal", "brand",
                            "La marca no existe en esta categoría y podrá proponerse para creación.", row.RowNumber);
                    }
                    else
                    {
                        references.Add(new ArticleImportReferencePreview(
                            "brand", row.BrandName, "permission_required", null, null, [], brandOptions));
                        AddIssue(issues, "blocking", "manage_catalog_permission_required", "brand",
                            "No tienes permiso para proponer marcas nuevas.", row.RowNumber);
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(row.SupplierRuc))
            {
                var supplier = suppliers.FirstOrDefault(item => item.Ruc == row.SupplierRuc);
                if (supplier is not null)
                {
                    references.Add(ExistingReference("supplier", row.SupplierRuc, supplier.Id, supplier.BusinessName));
                }
                else
                {
                    references.Add(new ArticleImportReferencePreview(
                        "supplier", row.SupplierRuc, "requires_registration", null, null, []));
                    AddIssue(issues, "blocking", "supplier_not_registered", "supplierRuc",
                        "No existe un proveedor activo con ese RUC. Registra o consulta el proveedor en OmniStock antes de confirmar la importación.", row.RowNumber);
                }
            }

            AnalyzeParameter(row.StatusName, "ESTADO", "status", parametersByTypeAndName, canManageMasterCatalog, row.RowNumber, issues, references);
            AnalyzeParameter(row.ConditionName, "CONDICION", "condition", parametersByTypeAndName, canManageMasterCatalog, row.RowNumber, issues, references);
            AnalyzeParameter(row.LocationName, "UBICACION", "location", parametersByTypeAndName, canManageMasterCatalog, row.RowNumber, issues, references);

            var acquisitionUnit = ResolveUnit(row.AcquisitionUnit, "acquisitionUnit", unitsByName, row.RowNumber, issues, references);
            var saleUnit = ResolveUnit(row.SaleUnit, "saleUnit", unitsByName, row.RowNumber, issues, references);

            if (category is not null)
            {
                var categoryAllowedIds = categoryUnits
                    .Where(item => item.CategoryId == category.Id)
                    .Select(item => item.MeasurementUnitId)
                    .ToHashSet();

                // Existing legacy categories with no configured units continue to allow the global catalog,
                // matching the current article form's compatibility behavior.
                if (categoryAllowedIds.Count > 0)
                {
                    if (acquisitionUnit is not null && !categoryAllowedIds.Contains(acquisitionUnit.Id))
                        AddIssue(issues, "error", "unit_not_allowed_for_category", "acquisitionUnit",
                            "La unidad de adquisición no está habilitada para esta categoría.", row.RowNumber);
                    if (saleUnit is not null && !categoryAllowedIds.Contains(saleUnit.Id))
                        AddIssue(issues, "error", "unit_not_allowed_for_category", "saleUnit",
                            "La unidad de stock/venta no está habilitada para esta categoría.", row.RowNumber);
                }

                var tracking = ParseTrackingMode(category.TrackingMode);
                var selectedSeries = seriesByCode.GetValueOrDefault(codeKey) ?? [];

                if (tracking == TrackingMode.Serialized)
                {
                    if (row.Stock is null || row.Stock.Value < 1 || row.Stock.Value > 1000 ||
                        decimal.Truncate(row.Stock.Value) != row.Stock.Value)
                        AddIssue(issues, "error", "invalid_serialized_stock", "stock",
                            "El stock de un artículo serializado debe ser un entero entre 1 y 1.000.", row.RowNumber);

                    if (selectedSeries.Count != (row.Stock ?? -1))
                        AddIssue(issues, "error", "series_count_mismatch", "series",
                            $"El artículo tiene stock {row.Stock?.ToString(CultureInfo.InvariantCulture) ?? "sin valor"} y {selectedSeries.Count} filas en SERIES.", row.RowNumber);

                    var serialKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var unit in selectedSeries)
                    {
                        if (string.IsNullOrWhiteSpace(unit.SerialNumber))
                            AddIssue(issues, "error", "required_serial_number", "series.serialNumber",
                                "Cada unidad serializada debe tener un número de serie.", unit.RowNumber);

                        var serialKey = CatalogNames.Key(unit.SerialNumber);
                        if (serialKey.Length > 0 && !serialKeys.Add(serialKey))
                            AddIssue(issues, "error", "duplicate_serial_number", "series.serialNumber",
                                $"El número de serie «{unit.SerialNumber}» está repetido para este artículo.", unit.RowNumber);
                        if (serialKey.Length > 0 && !serialsInWorkbook.Add(serialKey))
                            AddIssue(issues, "error", "duplicate_serial_in_file", "series.serialNumber",
                                $"El número de serie «{unit.SerialNumber}» está repetido en el archivo.", unit.RowNumber);

                        AnalyzeParameter(unit.StatusName, "ESTADO", "series.status",
                            parametersByTypeAndName, canManageMasterCatalog, unit.RowNumber, issues, references);
                    }
                }
                else if (selectedSeries.Count > 0)
                {
                    AddIssue(issues, "error", "series_not_allowed", "series",
                        "La hoja SERIES contiene filas para una categoría que no utiliza seguimiento serializado.", row.RowNumber);
                }

                if (!string.IsNullOrWhiteSpace(row.TrackingLabel) &&
                    !string.Equals(
                        CatalogNames.Key(row.TrackingLabel),
                        CatalogNames.Key(TrackingLabel(tracking)),
                        StringComparison.Ordinal))
                {
                    AddIssue(issues, "warning", "tracking_label_mismatch", "tracking",
                        "El tipo de seguimiento del archivo no coincide con la configuración de la categoría. Se utilizará la configuración actual de OmniStock.", row.RowNumber);
                }
            }
            else if (seriesByCode.TryGetValue(codeKey, out var unclassifiedSeries) && unclassifiedSeries.Count > 0)
            {
                AddIssue(issues, "warning", "series_waiting_for_category", "series",
                    "No se puede validar la cantidad de series hasta resolver la categoría.", row.RowNumber);
            }

            var status = DetermineRowStatus(issues);
            previewRows.Add(new ArticleImportPreviewRow(
                row.RowNumber,
                row.Code ?? string.Empty,
                row.Name ?? string.Empty,
                status,
                issues,
                references));
        }

        var summary = new ArticleImportSummary(
            TotalArticles: previewRows.Count,
            TotalSeries: data.Series.Count,
            ReadyRows: previewRows.Count(row => row.Status == "ready"),
            ReviewRows: previewRows.Count(row => row.Status == "needs_review"),
            BlockedRows: previewRows.Count(row => row.Status == "blocked"),
            InvalidRows: previewRows.Count(row => row.Status == "invalid"),
            WarningCount: previewRows.Sum(row => row.Issues.Count(issue => issue.Severity == "warning")),
            ErrorCount: previewRows.Sum(row => row.Issues.Count(issue => issue.Severity == "error")) +
                        globalDiagnostics.Count(issue => issue.Severity == "error"));

        return new AnalysisResult(new ArticleImportBatchSnapshot
        {
            CanManageMasterCatalog = canManageMasterCatalog,
            Summary = summary,
            Rows = previewRows,
            GlobalDiagnostics = globalDiagnostics
        });
    }

    private static void AnalyzeParameter(
        string? value,
        string parameterType,
        string field,
        IReadOnlyDictionary<string, List<Parameters>> parametersByTypeAndName,
        bool canManageMasterCatalog,
        int rowNumber,
        List<ArticleImportDiagnostic> issues,
        List<ArticleImportReferencePreview> references)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        if (references.Any(reference =>
                string.Equals(reference.ReferenceType, field, StringComparison.Ordinal) &&
                string.Equals(
                    CatalogNames.Key(reference.SubmittedValue),
                    CatalogNames.Key(value),
                    StringComparison.Ordinal)))
            return;

        var key = $"{parameterType}|{CatalogNames.Key(value)}";
        if (parametersByTypeAndName.TryGetValue(key, out var matches) && matches.Count == 1)
        {
            references.Add(ExistingReference(field, value, matches[0].Id, matches[0].Name));
            return;
        }

        var sameType = parametersByTypeAndName
            .Where(entry => entry.Key.StartsWith(parameterType + "|", StringComparison.Ordinal))
            .SelectMany(entry => entry.Value)
            .ToList();
        var similarItems = sameType.Where(item => CatalogNames.Similar(item.Name, value))
            .Take(5).ToList();
        var similar = similarItems.Select(item => item.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var parameterOptions = (similarItems.Count > 0 ? similarItems : sameType.Take(100))
            .Select(item => new ArticleImportReferenceCandidate(item.Id, item.Name, parameterType))
            .ToArray();

        if (similar.Length > 0)
        {
            references.Add(new ArticleImportReferencePreview(field, value, "similar", null, null, similar, parameterOptions));
            AddIssue(issues, "warning", "similar_parameter", field,
                "Hay parámetros con nombres similares. La relación requiere confirmación.", rowNumber);
        }
        else if (canManageMasterCatalog)
        {
            references.Add(new ArticleImportReferencePreview(field, value, "new_proposal", null, null, [], parameterOptions));
            AddIssue(issues, "warning", "new_parameter_proposal", field,
                "El parámetro no existe y podrá proponerse para creación en la confirmación.", rowNumber);
        }
        else
        {
            references.Add(new ArticleImportReferencePreview(field, value, "permission_required", null, null, [], parameterOptions));
            AddIssue(issues, "blocking", "manage_catalog_permission_required", field,
                "No tienes permiso para proponer parámetros nuevos.", rowNumber);
        }
    }

    private static MeasurementUnit? ResolveUnit(
        string? value,
        string field,
        IReadOnlyDictionary<string, MeasurementUnit> unitsByName,
        int rowNumber,
        List<ArticleImportDiagnostic> issues,
        List<ArticleImportReferencePreview> references)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            AddIssue(issues, "error", "required_unit", field, "La unidad de medida es obligatoria.", rowNumber);
            return null;
        }

        if (unitsByName.TryGetValue(CatalogNames.Key(value), out var unit))
        {
            references.Add(ExistingReference(field, value, unit.Id, unit.UnitName));
            return unit;
        }

        references.Add(new ArticleImportReferencePreview(field, value, "not_found", null, null, []));
        AddIssue(issues, "error", "unknown_measurement_unit", field,
            "La unidad no existe en el catálogo global y no puede crearse desde una importación de artículos.", rowNumber);
        return null;
    }

    private static ArticleImportReferencePreview ExistingReference(
        string type,
        string value,
        int id,
        string matchedValue) =>
        new(type, value, "existing", id, matchedValue, []);

    private static string DetermineRowStatus(IReadOnlyCollection<ArticleImportDiagnostic> issues)
    {
        if (issues.Any(issue => issue.Severity == "error")) return "invalid";
        if (issues.Any(issue => issue.Severity == "blocking")) return "blocked";
        if (issues.Any(issue => issue.Severity == "warning")) return "needs_review";
        return "ready";
    }

    private sealed record CategoryTrackingInference(TrackingMode? Mode, string? Error);

    private static Dictionary<string, CategoryTrackingInference> InferCategoryTrackingModes(
        IReadOnlyCollection<ArticleImportArticleData> articles,
        IReadOnlyDictionary<string, List<ArticleImportSeriesData>> seriesByCode)
    {
        var result = new Dictionary<string, CategoryTrackingInference>(StringComparer.Ordinal);

        foreach (var group in articles
                     .Where(row => !string.IsNullOrWhiteSpace(row.CategoryPath))
                     .GroupBy(row => CatalogNames.Key(row.CategoryPath), StringComparer.Ordinal))
        {
            var rowModes = group.Select(row =>
            {
                var seriesCount = seriesByCode.GetValueOrDefault(CatalogNames.Key(row.Code))?.Count ?? 0;
                return InferTrackingMode(row, seriesCount);
            }).ToList();

            var rowError = rowModes.FirstOrDefault(item => item.Error is not null)?.Error;
            if (rowError is not null)
            {
                result[group.Key] = new CategoryTrackingInference(null, rowError);
                continue;
            }

            var distinctModes = rowModes.Select(item => item.Mode!.Value).Distinct().ToArray();
            if (distinctModes.Length != 1)
            {
                result[group.Key] = new CategoryTrackingInference(
                    null,
                    "Los artículos que proponen esta misma categoría tienen formatos de stock o cantidades de series incompatibles. Unifica sus datos antes de continuar.");
                continue;
            }

            result[group.Key] = new CategoryTrackingInference(distinctModes[0], null);
        }

        return result;
    }

    private static CategoryTrackingInference InferTrackingMode(
        ArticleImportArticleData row,
        int seriesCount)
    {
        if (!row.Stock.HasValue)
            return new CategoryTrackingInference(null, "El stock es obligatorio para deducir el seguimiento de una categoría nueva.");

        var stock = row.Stock.Value;
        if (stock < 0)
            return new CategoryTrackingInference(null, "El stock no puede ser negativo.");

        if (row.StockHasDecimalSeparator)
        {
            if (seriesCount > 0)
                return new CategoryTrackingInference(
                    null,
                    "Un artículo con stock decimal no puede incluir números de serie. Corrige el stock o elimina las series.");
            return new CategoryTrackingInference(TrackingMode.Bulk, null);
        }

        if (decimal.Truncate(stock) != stock)
            return new CategoryTrackingInference(TrackingMode.Bulk, null);

        if (seriesCount > 0)
        {
            if (stock < 1 || stock > 1000 || seriesCount != stock)
                return new CategoryTrackingInference(
                    TrackingMode.Serialized,
                    "El seguimiento se deduce como serializado, pero el stock debe coincidir con la cantidad de números de serie (entre 1 y 1.000).");
            return new CategoryTrackingInference(TrackingMode.Serialized, null);
        }

        return new CategoryTrackingInference(TrackingMode.Standard, null);
    }

    private static bool IsSupportedTrackingMode(string? value)
    {
        var key = CatalogNames.Key(value).Replace(" ", string.Empty, StringComparison.Ordinal);
        return key is "0" or "standard" or "estandar" or
            "1" or "serialized" or "serializado" or
            "2" or "bulk" or "agranel";
    }

    private static TrackingMode ParseTrackingMode(string? value)
    {
        var key = CatalogNames.Key(value).Replace(" ", string.Empty, StringComparison.Ordinal);
        return key switch
        {
            "1" or "serialized" or "serializado" => TrackingMode.Serialized,
            "2" or "bulk" or "agranel" => TrackingMode.Bulk,
            _ => TrackingMode.Standard
        };
    }

    private static string TrackingLabel(TrackingMode mode) => mode switch
    {
        TrackingMode.Serialized => "Serializado",
        TrackingMode.Bulk => "A granel",
        _ => "Estándar"
    };

    private static Dictionary<int, string> BuildCategoryPaths(IReadOnlyCollection<Category> categories)
    {
        var byId = categories.ToDictionary(category => category.Id);
        var result = new Dictionary<int, string>();

        string Resolve(Category category, HashSet<int> path)
        {
            if (result.TryGetValue(category.Id, out var cached)) return cached;
            if (!path.Add(category.Id)) return category.Name;

            var name = category.Name.Trim();
            if (category.ParentCategoryId is int parentId &&
                byId.TryGetValue(parentId, out var parent))
            {
                name = $"{Resolve(parent, path)} / {name}";
            }

            path.Remove(category.Id);
            result[category.Id] = name;
            return name;
        }

        foreach (var category in categories)
            Resolve(category, []);

        return result;
    }

    private static string NormalizeParameterType(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var key = CatalogNames.Key(value);
        return string.Concat(key.Where(char.IsLetterOrDigit)).ToUpperInvariant();
    }

    private static bool IsValidRuc(string value) =>
        value.Length == 11 && value.All(character => character is >= '0' and <= '9');

    private static bool IsBlankRow(IXLWorksheet worksheet, int row, int columnCount)
    {
        for (var column = 1; column <= columnCount; column++)
        {
            var cell = worksheet.Cell(row, column);
            if (cell.HasFormula || !cell.IsEmpty()) return false;
        }
        return true;
    }

    private static string? ReadText(
        IXLCell cell,
        string field,
        int rowNumber,
        List<ArticleImportDiagnostic> issues,
        bool required = false,
        bool mustBeText = false)
    {
        if (cell.HasFormula)
        {
            AddIssue(issues, "error", "formula_not_allowed", field,
                "No se admiten fórmulas en las hojas de datos. Pega el resultado como valor.", rowNumber);
            return null;
        }

        if (cell.IsEmpty())
        {
            if (required)
                AddIssue(issues, "error", "required_field", field, "El campo es obligatorio.", rowNumber);
            return null;
        }

        if (mustBeText && cell.DataType != XLDataType.Text)
        {
            AddIssue(issues, "error", "identifier_must_be_text", field,
                "Este identificador debe almacenarse como texto en Excel para conservar los ceros iniciales.", rowNumber);
            return cell.GetFormattedString(CultureInfo.InvariantCulture).Trim();
        }

        var value = cell.GetFormattedString(CultureInfo.InvariantCulture).Trim();
        if (required && value.Length == 0)
            AddIssue(issues, "error", "required_field", field, "El campo es obligatorio.", rowNumber);

        return value.Length == 0 ? null : value;
    }

    private static decimal? ReadStock(
        IXLCell cell,
        int rowNumber,
        List<ArticleImportDiagnostic> issues,
        out bool hasDecimalSeparator)
    {
        var value = ReadDecimal(cell, "stock", rowNumber, issues, required: true);
        if (cell.DataType == XLDataType.Text)
        {
            var raw = cell.GetString().Trim();
            hasDecimalSeparator = raw.Contains('.') || raw.Contains(',');
        }
        else
        {
            // Numeric cells cannot preserve trailing zeros; fractional numeric values remain detectable.
            hasDecimalSeparator = value.HasValue && decimal.Truncate(value.Value) != value.Value;
        }

        return value;
    }

    private static decimal? ReadDecimal(
        IXLCell cell,
        string field,
        int rowNumber,
        List<ArticleImportDiagnostic> issues,
        bool required = false)
    {
        if (cell.HasFormula)
        {
            AddIssue(issues, "error", "formula_not_allowed", field,
                "No se admiten fórmulas en las hojas de datos. Pega el resultado como valor.", rowNumber);
            return null;
        }

        if (cell.IsEmpty())
        {
            if (required)
                AddIssue(issues, "error", "required_number", field, "El valor numérico es obligatorio.", rowNumber);
            return null;
        }

        if (cell.DataType == XLDataType.Number)
        {
            var number = cell.GetValue<double>();
            if (double.IsFinite(number) && decimal.TryParse(number.ToString("R", CultureInfo.InvariantCulture),
                    NumberStyles.Number, CultureInfo.InvariantCulture, out var numericValue))
                return numericValue;
        }

        var raw = cell.GetString().Trim();
        if (decimal.TryParse(raw, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var parsed))
            return parsed;

        if (!raw.Contains('.') && raw.Count(character => character == ',') == 1 &&
            decimal.TryParse(raw.Replace(',', '.'), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out parsed))
            return parsed;

        AddIssue(issues, "error", "invalid_number", field, "El valor no es un número válido.", rowNumber);
        return null;
    }

    private static int? ReadInteger(
        IXLCell cell,
        string field,
        int rowNumber,
        List<ArticleImportDiagnostic> issues)
    {
        var number = ReadDecimal(cell, field, rowNumber, issues);
        if (!number.HasValue) return null;
        if (decimal.Truncate(number.Value) == number.Value &&
            number.Value >= int.MinValue && number.Value <= int.MaxValue)
            return (int)number.Value;

        AddIssue(issues, "error", "integer_required", field, "El valor debe ser un número entero.", rowNumber);
        return null;
    }

    private static DateTime? ReadDate(
    IXLCell cell,
    string field,
    int rowNumber,
    List<ArticleImportDiagnostic> issues)
    {
        if (cell.HasFormula)
        {
            AddIssue(issues, "error", "formula_not_allowed", field,
                "No se admiten fórmulas en las hojas de datos. Pega el resultado como valor.", rowNumber);
            return null;
        }

        if (cell.IsEmpty()) return null;

        if (cell.DataType == XLDataType.DateTime)
            return DateTime.SpecifyKind(cell.GetValue<DateTime>(), DateTimeKind.Utc);

        if (cell.DataType == XLDataType.Number)
        {
            try { return DateTime.SpecifyKind(cell.GetDateTime(), DateTimeKind.Utc); }
            catch { }
        }

        var raw = cell.GetFormattedString(CultureInfo.InvariantCulture).Trim();
        if (DateTime.TryParse(raw, SpanishPeru, DateTimeStyles.None, out var spanishDate) ||
            DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out spanishDate))
            return DateTime.SpecifyKind(spanishDate.Date, DateTimeKind.Utc);

        AddIssue(issues, "error", "invalid_date", field,
            "La fecha no es válida. Utiliza el formato dd/mm/aaaa.", rowNumber);
        return null;
    }

    private static void AddIssue(
        List<ArticleImportDiagnostic> issues,
        string severity,
        string code,
        string field,
        string message,
        int rowNumber) =>
        issues.Add(new ArticleImportDiagnostic(severity, code, field, message, rowNumber));

    private async Task RefreshWaitingBrandReferencesAsync(
        List<ArticleImportPreviewRow> rows,
        ArticleImportWorkbookData data,
        int companyId,
        bool canManageMasterCatalog,
        CancellationToken cancellationToken)
    {
        var masterInventoryId = await inventoryScope.GetActiveMasterInventoryIdAsync(
            companyId, cancellationToken) ?? 0;

        var parameters = await db.Parameters.AsNoTracking()
            .Where(parameter => parameter.CompanyId == companyId &&
                (parameter.InventoryId == 0 ||
                 (masterInventoryId > 0 && parameter.InventoryId == masterInventoryId)))
            .ToListAsync(cancellationToken);

        var parametersByTypeAndName = parameters
            .GroupBy(item => $"{NormalizeParameterType(item.ParameterType)}|{CatalogNames.Key(item.Name)}")
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);

        var activeBrands = await db.Brands.AsNoTracking()
            .Where(brand => brand.CompanyId == companyId && brand.IsActive)
            .OrderBy(brand => brand.Name)
            .ToListAsync(cancellationToken);

        var brandsByCategoryId = activeBrands
            .GroupBy(brand => brand.CategoryId)
            .ToDictionary(group => group.Key, group => group.ToList());

        var categories = await db.Categories.AsNoTracking()
            .Where(category => category.CompanyId == companyId && category.IsActive)
            .ToListAsync(cancellationToken);

        var categoriesById = categories.ToDictionary(category => category.Id);

        var categoryUnits = await db.CategoryMeasurementUnits.AsNoTracking()
            .Where(link => link.CompanyId == companyId)
            .ToListAsync(cancellationToken);

        var allowedUnitsByCategoryId = categoryUnits
            .GroupBy(link => link.CategoryId)
            .ToDictionary(group => group.Key, group => group.Select(link => link.MeasurementUnitId).ToHashSet());

        var articlesByRowNumber = data.Articles.ToDictionary(item => item.RowNumber);
        var seriesByArticleCode = data.Series
            .Where(item => !string.IsNullOrWhiteSpace(item.ArticleCode))
            .GroupBy(item => CatalogNames.Key(item.ArticleCode), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);

        var serialsInWorkbook = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rowIndex in Enumerable.Range(0, rows.Count))
        {
            var row = rows[rowIndex];
            var references = row.References.ToList();
            var categoryIndex = references.FindIndex(reference =>
                reference.ReferenceType == "category" &&
                reference.Status is "resolved_existing" or "approved_new");

            if (categoryIndex < 0)
                continue;

            var categoryReference = references[categoryIndex];
            var brandIndex = references.FindIndex(reference =>
                reference.ReferenceType == "brand" &&
                reference.Status == "waiting_for_category");

            var issues = row.Issues.Where(issue =>
                issue.Code is not (
                    "series_waiting_for_category" or
                    "series_not_allowed" or
                    "invalid_serialized_stock" or
                    "series_count_mismatch" or
                    "required_serial_number" or
                    "duplicate_serial_number" or
                    "duplicate_serial_in_file" or
                    "unit_not_allowed_for_category")).ToList();

            if (brandIndex >= 0)
            {
                var brandReference = references[brandIndex];

                if (categoryReference.Status == "resolved_existing" &&
                    categoryReference.ResolvedId is int categoryId)
                {
                    var brands = brandsByCategoryId.GetValueOrDefault(categoryId) ?? [];
                    var exact = brands.FirstOrDefault(brand =>
                        CatalogNames.Key(brand.Name) == CatalogNames.Key(brandReference.SubmittedValue));

                    if (exact is not null)
                    {
                        references[brandIndex] = brandReference with
                        {
                            Status = "resolved_existing",
                            ResolvedId = exact.Id,
                            MatchedValue = exact.Name,
                            Candidates = [],
                            ResolutionAction = "select_existing"
                        };
                    }
                    else
                    {
                        var similar = brands.Where(brand =>
                            CatalogNames.Similar(brand.Name, brandReference.SubmittedValue)).ToList();
                        var candidates = (similar.Count > 0 ? similar : brands.Take(100).ToList())
                            .Select(brand => new ArticleImportReferenceCandidate(
                                brand.Id, brand.Name, categoryReference.MatchedValue))
                            .ToArray();
                        var suggestions = similar.Select(brand => brand.Name).ToArray();
                        var nextStatus = similar.Count > 0
                            ? "similar"
                            : canManageMasterCatalog ? "new_proposal" : "permission_required";

                        references[brandIndex] = brandReference with
                        {
                            Status = nextStatus,
                            Candidates = candidates,
                            Suggestions = suggestions
                        };

                        if (nextStatus == "new_proposal")
                        {
                            issues.Add(new ArticleImportDiagnostic(
                                "warning", "new_brand_proposal", "brand",
                                "La marca no existe en esta categoría y podrá proponerse para creación.",
                                row.RowNumber));
                        }
                        else if (nextStatus == "permission_required")
                        {
                            issues.Add(new ArticleImportDiagnostic(
                                "blocking", "manage_catalog_permission_required", "brand",
                                "No tienes permiso para proponer marcas nuevas.",
                                row.RowNumber));
                        }
                        else
                        {
                            issues.Add(new ArticleImportDiagnostic(
                                "warning", "similar_brand", "brand",
                                "Hay marcas similares para esta categoría. Debes seleccionar una o confirmar la propuesta.",
                                row.RowNumber));
                        }
                    }
                }
                else if (categoryReference.Status == "approved_new")
                {
                    references[brandIndex] = brandReference with
                    {
                        Status = canManageMasterCatalog ? "new_proposal" : "permission_required",
                        Candidates = []
                    };
                    issues.Add(new ArticleImportDiagnostic(
                        canManageMasterCatalog ? "warning" : "blocking",
                        canManageMasterCatalog ? "new_brand_proposal" : "manage_catalog_permission_required",
                        "brand",
                        canManageMasterCatalog
                            ? "La nueva categoría aún no existe físicamente; la marca se propondrá para esa categoría al confirmar."
                            : "No tienes permiso para proponer marcas nuevas.",
                        row.RowNumber));
                }
            }

            Category? categoryForValidation = null;
            if (categoryReference.Status == "resolved_existing" && categoryReference.ResolvedId is int resolvedCatId)
            {
                categoriesById.TryGetValue(resolvedCatId, out categoryForValidation);
            }
            else if (categoryReference.TemplateId is int tplId && tplId > 0)
            {
                if (categoriesById.TryGetValue(tplId, out var tpl) &&
                    tpl.InventoryId == masterInventoryId &&
                    tpl.ParentCategoryId.HasValue)
                {
                    categoryForValidation = tpl;
                }
            }
            else if (categoryReference.CategoryCreationMode == "scratch" &&
                     IsSupportedTrackingMode(categoryReference.TrackingMode))
            {
                categoryForValidation = new Category { TrackingMode = categoryReference.TrackingMode };
            }

            articlesByRowNumber.TryGetValue(row.RowNumber, out var sourceArticle);
            if (categoryForValidation is null || sourceArticle is null)
            {
                issues.Add(new ArticleImportDiagnostic(
                    "error", "category_configuration_unavailable", "category",
                    "No se pudo validar la configuración de la categoría seleccionada. Actualiza la vista previa.",
                    row.RowNumber));
            }
            else
            {
                var selectedSeries = seriesByArticleCode.GetValueOrDefault(CatalogNames.Key(sourceArticle.Code)) ?? [];
                var tracking = ParseTrackingMode(categoryForValidation.TrackingMode);

                if (tracking == TrackingMode.Serialized)
                {
                    if (sourceArticle.Stock is null || sourceArticle.Stock.Value < 1 ||
                        sourceArticle.Stock.Value > 1000 ||
                        decimal.Truncate(sourceArticle.Stock.Value) != sourceArticle.Stock.Value)
                        AddIssue(issues, "error", "invalid_serialized_stock", "stock",
                            "El stock de un artículo serializado debe ser un entero entre 1 y 1.000.", row.RowNumber);

                    if (selectedSeries.Count != (sourceArticle.Stock ?? -1))
                        AddIssue(issues, "error", "series_count_mismatch", "series",
                            $"El artículo tiene stock {sourceArticle.Stock?.ToString(CultureInfo.InvariantCulture) ?? "sin valor"} y {selectedSeries.Count} filas en SERIES.",
                            row.RowNumber);

                    var serialsForArticle = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var unit in selectedSeries)
                    {
                        if (string.IsNullOrWhiteSpace(unit.SerialNumber))
                            AddIssue(issues, "error", "required_serial_number", "series.serialNumber",
                                "Cada unidad serializada debe tener un número de serie.", unit.RowNumber);

                        var serial = (unit.SerialNumber ?? string.Empty).Trim();
                        if (serial.Length > 0 && !serialsForArticle.Add(serial))
                            AddIssue(issues, "error", "duplicate_serial_number", "series.serialNumber",
                                $"El número de serie «{unit.SerialNumber}» está repetido para este artículo.", unit.RowNumber);
                        if (serial.Length > 0 && !serialsInWorkbook.Add(serial))
                            AddIssue(issues, "error", "duplicate_serial_in_file", "series.serialNumber",
                                $"El número de serie «{unit.SerialNumber}» está repetido en el archivo.", unit.RowNumber);

                        AnalyzeParameter(unit.StatusName, "ESTADO", "series.status",
                            parametersByTypeAndName, canManageMasterCatalog,
                            unit.RowNumber, issues, references);
                    }
                }
                else if (selectedSeries.Count > 0)
                {
                    AddIssue(issues, "error", "series_not_allowed", "series",
                        "La hoja SERIES contiene filas para una categoría que no utiliza seguimiento serializado.",
                        row.RowNumber);
                }

                HashSet<int>? allowedUnitIds = null;
                if (categoryReference.Status == "resolved_existing" && categoryForValidation.Id > 0)
                    allowedUnitsByCategoryId.TryGetValue(categoryForValidation.Id, out allowedUnitIds);
                else if (categoryReference.TemplateId is int templateId && templateId > 0)
                    allowedUnitsByCategoryId.TryGetValue(templateId, out allowedUnitIds);

                if (allowedUnitIds is { Count: > 0 })
                {
                    foreach (var unitReferenceType in new[] { "acquisitionUnit", "saleUnit" })
                    {
                        var unitReference = references.FirstOrDefault(reference =>
                            reference.ReferenceType == unitReferenceType);
                        if (unitReference?.ResolvedId is int unitId && !allowedUnitIds.Contains(unitId))
                            AddIssue(issues, "error", "unit_not_allowed_for_category", unitReferenceType,
                                unitReferenceType == "acquisitionUnit"
                                    ? "La unidad de adquisición no está habilitada para esta categoría."
                                    : "La unidad de stock/venta no está habilitada para esta categoría.",
                                row.RowNumber);
                    }
                }
            }

            rows[rowIndex] = row with
            {
                References = references,
                Issues = issues,
                Status = DetermineRowStatus(issues)
            };
        }
    }

    private async Task<bool> IsValidExistingCandidateAsync(
        string referenceType,
        int selectedId,
        ArticleImportPreviewRow row,
        int companyId,
        int inventoryId,
        int masterInventoryId,
        CancellationToken cancellationToken)
    {
        switch (referenceType)
        {
            case "category":
                return await db.Categories.AsNoTracking().AnyAsync(category =>
                    category.Id == selectedId &&
                    category.CompanyId == companyId &&
                    category.IsActive &&
                    category.ParentCategoryId.HasValue &&
                    (category.InventoryId == inventoryId ||
                     (masterInventoryId > 0 && category.InventoryId == masterInventoryId)),
                    cancellationToken);

            case "brand":
            {
                var categoryReference = row.References.FirstOrDefault(item => item.ReferenceType == "category");
                if (categoryReference?.ResolvedId is not int categoryId ||
                    categoryReference.Status is not ("existing" or "resolved_existing"))
                    return false;

                return await db.Brands.AsNoTracking().AnyAsync(brand =>
                    brand.Id == selectedId &&
                    brand.CompanyId == companyId &&
                    brand.CategoryId == categoryId &&
                    brand.IsActive,
                    cancellationToken);
            }

            case "status":
            case "series.status":
                return await IsValidParameterCandidateAsync(
                    selectedId, "ESTADO", companyId, masterInventoryId, cancellationToken);

            case "condition":
                return await IsValidParameterCandidateAsync(
                    selectedId, "CONDICION", companyId, masterInventoryId, cancellationToken);

            case "location":
                return await IsValidParameterCandidateAsync(
                    selectedId, "UBICACION", companyId, masterInventoryId, cancellationToken);

            default:
                return false;
        }
    }

    private async Task<bool> IsValidParameterCandidateAsync(
        int selectedId,
        string expectedType,
        int companyId,
        int masterInventoryId,
        CancellationToken cancellationToken) =>
        await db.Parameters.AsNoTracking().AnyAsync(parameter =>
            parameter.Id == selectedId &&
            parameter.CompanyId == companyId &&
            NormalizeParameterType(parameter.ParameterType) == expectedType &&
            (parameter.InventoryId == 0 ||
             (masterInventoryId > 0 && parameter.InventoryId == masterInventoryId)),
            cancellationToken);

    private async Task<bool> IsValidCategoryTemplateAsync(
        int templateId,
        int companyId,
        int masterInventoryId,
        CancellationToken cancellationToken) =>
        await db.Categories.AsNoTracking().AnyAsync(category =>
            category.Id == templateId &&
            category.CompanyId == companyId &&
            category.IsActive &&
            category.ParentCategoryId.HasValue &&
            masterInventoryId > 0 &&
            category.InventoryId == masterInventoryId,
            cancellationToken);

    private static string ResolutionKey(int rowNumber, string referenceType, string submittedValue) =>
        $"{rowNumber}|{referenceType}|{CatalogNames.Key(submittedValue)}";

    private static bool IsResolutionIssueForField(ArticleImportDiagnostic issue, string referenceType)
    {
        var matchingCodes = referenceType switch
        {
            "category" => new[]
            {
                "similar_category", "ambiguous_category", "category_template_required",
                "manage_catalog_permission_required", "series_waiting_for_category"
            },
            "brand" => new[]
            {
                "similar_brand", "new_brand_proposal", "manage_catalog_permission_required"
            },
            "status" or "condition" or "location" or "series.status" => new[]
            {
                "similar_parameter", "new_parameter_proposal", "manage_catalog_permission_required"
            },
            _ => []
        };

        if (referenceType == "category" && issue.Code == "series_waiting_for_category")
            return true;

        return string.Equals(issue.Field, referenceType, StringComparison.Ordinal) &&
               matchingCodes.Contains(issue.Code, StringComparer.Ordinal);
    }

    private static ArticleImportBatchSnapshot DeserializeSnapshot(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<ArticleImportBatchSnapshot>(json, JsonOptions)
                ?? throw new JsonException("Empty preview.");
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("El lote de importación tiene una vista previa dañada.");
        }
    }

    private static ArticleImportPreviewPage BuildPage(
        ImportBatch batch,
        ArticleImportBatchSnapshot snapshot,
        int requestedPage,
        int requestedPageSize,
        bool reusedExistingBatch)
    {
        var pageSize = Math.Clamp(requestedPageSize, 10, 200);
        var totalPages = Math.Max(1, (snapshot.Rows.Count + pageSize - 1) / pageSize);
        var page = Math.Clamp(requestedPage, 1, totalPages);
        var rows = snapshot.Rows
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToArray();

        return new ArticleImportPreviewPage(
            batch.Id,
            batch.Status,
            batch.InventoryId,
            batch.OriginalFileName,
            batch.CreatedAtUtc,
            batch.ExpiresAtUtc,
            snapshot.CanManageMasterCatalog,
            reusedExistingBatch,
            snapshot.Summary,
            page,
            pageSize,
            totalPages,
            rows,
            snapshot.GlobalDiagnostics);
    }

    private sealed record ParsedWorkbook(
        ArticleImportWorkbookData Data,
        Dictionary<int, List<ArticleImportDiagnostic>> ParseIssuesByRow,
        List<ArticleImportDiagnostic> GlobalDiagnostics);

    private sealed record AnalysisResult(ArticleImportBatchSnapshot Snapshot);
}
