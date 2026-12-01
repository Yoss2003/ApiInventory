using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using InventoryAPI.Models;
using InventoryAPI.Models.DTO;
using InventoryAPI.Services;

namespace InventoryAPI.Tests;

public sealed class ArticleWriteMapperTests
{
    private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public void ToEntity_MapsFrontendSerializedDetailsAndKeepsSerialNumbersAsText()
    {
        const string payload = """
        {
          "inventoryId": 10,
          "categoryId": 101,
          "brandId": 200,
          "code": "PORT-001",
          "barcode": "075000000001",
          "name": "Portátil",
          "model": "Modelo X",
          "tracking": 1,
          "stock": 2,
          "measurementUnit": "Unidad",
          "acquisitionUnit": "Unidad",
          "saleUnit": "Unidad",
          "conversionFactor": 1,
          "actionId": 1,
          "details": [
            {
              "serialNumber": "000012345678",
              "attr1": "16 GB",
              "attr2": "512 GB",
              "attr3": "Negro",
              "attr4": "",
              "attr5": "",
              "attr6": "",
              "isActive": true
            },
            {
              "serialNumber": "000012345679",
              "attr1": "16 GB",
              "attr2": "512 GB",
              "attr3": "Negro",
              "statusId": 400,
              "isActive": true
            }
          ]
        }
        """;

        var dto = JsonSerializer.Deserialize<ArticleWriteDto>(payload, WebJsonOptions);

        Assert.NotNull(dto);
        Assert.Equal(2, dto.Details.Count);
        var article = ArticleWriteMapper.ToEntity(dto);

        Assert.Equal(2, article.Details.Count);
        Assert.Collection(
            article.Details.OrderBy(detail => detail.SerialNumber),
            first =>
            {
                Assert.Equal("000012345678", first.SerialNumber);
                Assert.Equal("16 GB", first.Attr1);
                Assert.Equal("512 GB", first.Attr2);
                Assert.Equal("Negro", first.Attr3);
                Assert.Equal(0, first.ArticleId);
            },
            second =>
            {
                Assert.Equal("000012345679", second.SerialNumber);
                Assert.Equal(400, second.StatusId);
            });
    }

    [Fact]
    public void ToEntity_AssignsExistingArticleIdToNestedDetailsAndPreservesDetailId()
    {
        var dto = new ArticleWriteDto
        {
            InventoryId = 10,
            CategoryId = 101,
            BrandId = 200,
            Code = "PORT-001",
            Name = "Portátil",
            Model = "Modelo X",
            Tracking = TrackingMode.Serialized,
            Stock = 1,
            MeasurementUnit = "Unidad",
            ActionId = 1,
            Details =
            [
                new ArticleInitialDetailWriteDto
                {
                    Id = 81,
                    SerialNumber = "SN-EDIT-001",
                    Attr1 = "32 GB"
                }
            ]
        };

        var article = ArticleWriteMapper.ToEntity(dto, id: 55);
        var detail = Assert.Single(article.Details);

        Assert.Equal(55, article.Id);
        Assert.Equal(55, detail.ArticleId);
        Assert.Equal(81, detail.Id);
        Assert.Equal("SN-EDIT-001", detail.SerialNumber);
        Assert.Equal("32 GB", detail.Attr1);
    }

    [Fact]
    public void ArticleWriteDto_RejectsMoreThanOneThousandInitialDetails()
    {
        var dto = new ArticleWriteDto
        {
            InventoryId = 10,
            CategoryId = 101,
            BrandId = 200,
            Code = "PORT-001",
            Name = "Portátil",
            Model = "Modelo X",
            Tracking = Models.TrackingMode.Serialized,
            Stock = 1001,
            MeasurementUnit = "Unidad",
            ActionId = 1,
            Details = Enumerable.Range(1, 1001)
                .Select(index => new ArticleInitialDetailWriteDto
                {
                    SerialNumber = $"SN-{index:D4}"
                }).ToList()
        };

        var results = new List<ValidationResult>();
        var isValid = Validator.TryValidateObject(dto, new ValidationContext(dto), results, validateAllProperties: true);

        Assert.False(isValid);
        Assert.Contains(results, result => result.MemberNames.Contains(nameof(ArticleWriteDto.Details)));
    }

    [Fact]
    public void ArticleWriteDtoWithoutDetails_MapsToEmptyCollection()
    {
        var dto = JsonSerializer.Deserialize<ArticleWriteDto>("""
            {
              "inventoryId": 10,
              "categoryId": 101,
              "brandId": 200,
              "code": "STOCK-001",
              "name": "Artículo estándar",
              "model": "Modelo",
              "tracking": 0,
              "stock": 5,
              "measurementUnit": "Unidad",
              "actionId": 1
            }
            """, WebJsonOptions);

        Assert.NotNull(dto);
        Assert.Empty(ArticleWriteMapper.ToEntity(dto).Details);
    }
}
