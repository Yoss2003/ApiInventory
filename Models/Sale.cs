using System.ComponentModel.DataAnnotations;
using InventoryAPI.Models.Interfaces;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;

namespace InventoryAPI.Models
{
    public enum PaymentType
    {
        Efectivo,
        Tarjeta,
        Yape,
        Plin,
        Bim,
        Transferencia,
        Cuotas,
        IzipayQr
    }

    public class Sale
    {
        public int Id { get; set; }

        public int UserId { get; set; }
        public User? User { get; set; }
        public DateTime SaleDate { get; set; }
        public PaymentType PaymentType { get; set; }
        public int SalesModeId { get; set; }
        public SalesMode? SalesMode { get; set; }
        public string? CustomerName { get; set; }
        [StringLength(2)] public string? CpeType { get; set; }
        [StringLength(2)] public string? BuyerDocumentType { get; set; }
        [StringLength(20)] public string? BuyerDocumentNumber { get; set; }
        [StringLength(500)] public string? BuyerAddress { get; set; }
        public int? CustomerId { get; set; }
        [JsonIgnore] public Customer? Customer { get; set; }
        [JsonIgnore] public List<SaleCustomerBenefitUsage> BenefitUsages { get; set; } = [];
        public decimal TotalAmount { get; set; }
        public string? Notes { get; set; }
        public decimal? AmountReceived { get; set; }
        public decimal? ChangeGiven { get; set; }
        public int CompanyId { get; set; }

        // Campos de entrada; conservan intacto el contrato y esquema histórico de Sale.
        [NotMapped] public string? PaymentGroup { get; set; }
        [NotMapped] public string? DigitalWallet { get; set; }
        [NotMapped] public SaleInstallmentPlanRequest? InstallmentPlan { get; set; }
        [JsonIgnore] public List<SaleInstallment> Installments { get; set; } = [];
        public List<SaleDetail> SaleDetails { get; set; } = new List<SaleDetail>();
    }
}