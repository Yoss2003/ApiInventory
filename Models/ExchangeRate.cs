using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace InventoryAPI.Models
{
    public class ExchangeRate
    {
        [Key]
        public int Id { get; set; }

        [Required]
        [StringLength(10)]
        public string BaseCurrency { get; set; } = "USD"; // Siempre "USD" para SUNAT

        [Required]
        [StringLength(10)]
        public string QuoteCurrency { get; set; } = "PEN"; // Siempre "PEN" para Perú (Soles)

        [Column(TypeName = "decimal(18,4)")]
        public decimal? BuyPrice { get; set; } // SUNAT USD: cotización de compra

        [Column(TypeName = "decimal(18,4)")]
        public decimal? SellPrice { get; set; } // SUNAT USD: cotización de venta

        [Column(TypeName = "decimal(18,4)")]
        public decimal? AccountingPrice { get; set; } // SBS: cotización contable única (USD/EUR)

        public DateTime? AccountingDate { get; set; } // Fecha de publicación propia de la cotización contable SBS

        [Required]
        public DateTime Date { get; set; } // Fecha oficial del tipo de cambio asignado por SUNAT
    }
}