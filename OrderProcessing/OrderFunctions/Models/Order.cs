//using System;
//using System.Collections.Generic;
//using System.Text;

//namespace OrderFunctions.Models
//{
//    internal class Order
//    {
//    }
//}
namespace OrderFunctions.Models;

public class OrderItem
{
    public string Sku { get; set; } = "";
    public int Quantity { get; set; }
    public decimal UnitPrice { get; set; }
}

// 1) What the client sends to POST /api/orders
public class PlaceOrderRequest
{
    public string CustomerName { get; set; } = "";
    public string CustomerEmail { get; set; } = "";
    public List<OrderItem> Items { get; set; } = new();
}

// 2) The message put on the Storage Queue "orders-queue"
public class OrderMessage
{
    public string OrderId { get; set; } = "";
    public string CustomerName { get; set; } = "";
    public string CustomerEmail { get; set; } = "";
    public List<OrderItem> Items { get; set; } = new();
    public DateTime PlacedAtUtc { get; set; }
}

// 3) The document stored in Cosmos DB (serialized as camelCase, so Id becomes "id")
public class Order
{
    public string Id { get; set; } = "";
    public string CustomerName { get; set; } = "";
    public string CustomerEmail { get; set; } = "";
    public List<OrderItem> Items { get; set; } = new();
    public decimal Total { get; set; }
    public string Status { get; set; } = "Pending";   // Pending > Confirmed > NotificationSent
    public DateTime PlacedAtUtc { get; set; }
    public DateTime? ConfirmedAtUtc { get; set; }
    public DateTime? NotificationSentAtUtc { get; set; }
}

// 4) The event sent on the Service Bus queue "order-notifications"
public class OrderNotification
{
    public string OrderId { get; set; } = "";
    public string CustomerName { get; set; } = "";
    public string CustomerEmail { get; set; } = "";
    public decimal Total { get; set; }
}