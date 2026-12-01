namespace InventoryAPI.Services.ImportExport;

/// <summary>
/// Stable column contract shared by the article template, export and import parser.
/// A schema version change is required whenever the order or meaning of these columns changes.
/// </summary>
public static class ArticleExcelSchema
{
    public const string Module = "articles";
    public const string Version = "1.0";
    public const string ArticlesSheetName = "ARTICULOS";
    public const string SeriesSheetName = "SERIES";

    public static readonly string[] ArticleHeaders =
    [
        "Código / SKU*",
        "Código de barras",
        "Nombre*",
        "Modelo*",
        "Categoría*",
        "Marca*",
        "Presentación",
        "Stock*",
        "Unidad de adquisición*",
        "Unidad de stock / venta*",
        "Factor de conversión*",
        "Precio de compra",
        "Moneda de compra",
        "Precio de venta",
        "Moneda de venta",
        "RUC del proveedor",
        "Estado",
        "Condición",
        "Ubicación",
        "Fecha de adquisición",
        "Fin de garantía",
        "Vida útil (meses)",
        "Activo fijo",
        "Observaciones",
        "Atributo 1",
        "Atributo 2",
        "Atributo 3",
        "Atributo 4",
        "Atributo 5",
        "Atributo 6",
        "Tipo de seguimiento (informativo)"
    ];

    public static readonly string[] SeriesHeaders =
    [
        "Código / SKU del artículo*",
        "Número de serie*",
        "Atributo 1",
        "Atributo 2",
        "Atributo 3",
        "Atributo 4",
        "Atributo 5",
        "Atributo 6",
        "Estado"
    ];
}
