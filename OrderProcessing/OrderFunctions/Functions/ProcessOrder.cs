//using System;
//using System.Collections.Generic;
//using System.Text;

//namespace OrderFunctions.Functions
//{
//    internal class ProcessOrder
//    {
//    }
//}
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using OrderFunctions.Models;
using OrderFunctions.Services;

namespace OrderFunctions.Functions;

public class ProcessOrder
{
    private readonly OrderRepository _orders;
    private readonly ILogger<ProcessOrder> _logger;

    public ProcessOrder(OrderRepository orders, ILogger<ProcessOrder> logger)
    {
        _orders = orders;
        _logger = logger;
    }

    [Function("ProcessOrder")]
    [ServiceBusOutput("order-notifications", Connection = "ServiceBusConnection")]
    public async Task<OrderNotification> Run(
        [QueueTrigger("orders-queue", Connection = "AzureWebJobsStorage")] OrderMessage message)
    {
        _logger.LogInformation("Processing order {OrderId} for {Email}", message.OrderId, message.CustomerEmail);

        var order = new Order
        {
            Id = message.OrderId,
            CustomerName = message.CustomerName,
            CustomerEmail = message.CustomerEmail,
            Items = message.Items,
            Total = message.Items.Sum(i => i.Quantity * i.UnitPrice),
            Status = "Confirmed",
            PlacedAtUtc = message.PlacedAtUtc,
            ConfirmedAtUtc = DateTime.UtcNow
        };

        await _orders.UpsertAsync(order);
        _logger.LogInformation("Order {OrderId} saved to Cosmos DB, total {Total}", order.Id, order.Total);

        // This return value is sent to the Service Bus queue "order-notifications"
        return new OrderNotification
        {
            OrderId = order.Id,
            CustomerName = order.CustomerName,
            CustomerEmail = order.CustomerEmail,
            Total = order.Total
        };
    }
}