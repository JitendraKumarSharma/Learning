using System.ComponentModel.DataAnnotations;

namespace MicroserviceKafka.Model
{
    public class OrderModel
    {
        public int Id { get; set; }

        [Required, StringLength(200, MinimumLength = 1)]
        public string CustomerName { get; set; } = string.Empty;

        [Range(1, int.MaxValue)]
        public int ProductId { get; set; }

        [Range(1, 10_000)]
        public int Quantity { get; set; }

        public DateTime OrderDate { get; set; }

        // Set by the server: Pending until the Product service reserves (or rejects) the stock.
        public string Status { get; set; } = OrderStatus.Pending;
        public string? RejectionReason { get; set; }
    }
}
