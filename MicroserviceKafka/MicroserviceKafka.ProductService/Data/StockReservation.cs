namespace MicroserviceKafka.ProductService.Data
{
    // One row per processed order. The OrderId primary key makes stock reservation
    // idempotent: a redelivered Kafka message can never decrement stock twice.
    public class StockReservation
    {
        public int OrderId { get; set; }
        public int ProductId { get; set; }
        public int Quantity { get; set; }
        public string Status { get; set; } = string.Empty;
        public string? Reason { get; set; }
        public DateTime ProcessedAt { get; set; }
    }
}
