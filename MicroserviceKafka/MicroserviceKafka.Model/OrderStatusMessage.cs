namespace MicroserviceKafka.Model
{
    // Published by the Product service after it tries to reserve stock for an order.
    public class OrderStatusMessage
    {
        public int OrderId { get; set; }
        public string Status { get; set; } = OrderStatus.Pending;
        public string? Reason { get; set; }
    }
}
