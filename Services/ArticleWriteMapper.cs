using InventoryAPI.Models;
using InventoryAPI.Models.DTO;

namespace InventoryAPI.Services;

/// <summary>
/// Explicitly maps article write contracts to entities.
/// Nested initial details always belong to the article being written; any client-supplied
/// ArticleId is intentionally ignored so the request cannot assign a detail to another article.
/// </summary>
public static class ArticleWriteMapper
{
    public static Article ToEntity(ArticleWriteDto dto, int id = 0)
    {
        ArgumentNullException.ThrowIfNull(dto);

        return new Article
        {
            Id = id,
            InventoryId = dto.InventoryId,
            CategoryId = dto.CategoryId,
            BrandId = dto.BrandId,
            Code = dto.Code,
            Barcode = dto.Barcode,
            Name = dto.Name,
            Model = dto.Model,
            SerialNumber = dto.SerialNumber,
            Tracking = dto.Tracking,
            Presentation = dto.Presentation,
            LocationId = dto.LocationId,
            StatusId = dto.StatusId,
            ConditionId = dto.ConditionId,
            Stock = dto.Stock,
            MeasurementUnit = dto.MeasurementUnit,
            AcquisitionUnit = dto.AcquisitionUnit,
            SaleUnit = dto.SaleUnit,
            ConversionFactor = dto.ConversionFactor,
            AcquisitionPrice = dto.AcquisitionPrice,
            AcquisitionCurrency = dto.AcquisitionCurrency,
            SalePrice = dto.SalePrice,
            SaleCurrency = dto.SaleCurrency,
            SupplierId = dto.SupplierId,
            CurrentEmployeeId = dto.CurrentEmployeeId,
            PreviousEmployeeId = dto.PreviousEmployeeId,
            FixedAsset = dto.FixedAsset,
            UsefulLifeMonths = dto.UsefulLifeMonths,
            WarrantyEndDate = dto.WarrantyEndDate,
            AcquisitionDate = dto.AcquisitionDate,
            DepartureDate = dto.DepartureDate,
            DecommissionDate = dto.DecommissionDate,
            ActionId = dto.ActionId,
            Characteristics = dto.Characteristics,
            Observation = dto.Observation,
            MainPhotoPath = dto.MainPhotoPath,
            MainVoucherPath = dto.MainVoucherPath,
            Details = dto.Details is { } details
                ? details.Select(detail => ToInitialDetailEntity(detail, id)).ToList()
                : []
        };
    }

    public static ArticleDetails ToDetailEntity(ArticleDetailWriteDto dto, int id = 0)
    {
        ArgumentNullException.ThrowIfNull(dto);

        return new ArticleDetails
        {
            Id = id,
            ArticleId = dto.ArticleId,
            SerialNumber = dto.SerialNumber,
            Attr1 = dto.Attr1,
            Attr2 = dto.Attr2,
            Attr3 = dto.Attr3,
            Attr4 = dto.Attr4,
            Attr5 = dto.Attr5,
            Attr6 = dto.Attr6,
            StatusId = dto.StatusId
        };
    }

    private static ArticleDetails ToInitialDetailEntity(
        ArticleInitialDetailWriteDto dto,
        int articleId)
    {
        return new ArticleDetails
        {
            Id = dto.Id ?? 0,
            ArticleId = articleId,
            SerialNumber = dto.SerialNumber,
            Attr1 = dto.Attr1,
            Attr2 = dto.Attr2,
            Attr3 = dto.Attr3,
            Attr4 = dto.Attr4,
            Attr5 = dto.Attr5,
            Attr6 = dto.Attr6,
            StatusId = dto.StatusId
        };
    }
}
