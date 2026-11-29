//using System;
//using System.Collections.Generic;
//using System.Text;

//namespace OrderFunctions.Functions
//{
//    internal class PlaceOrder
//    {
//    }
//}
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using OrderFunctions.Models;

namespace OrderFunctions.Functions;

public class PlaceOrder
{
    private readonly ILogger<PlaceOrder> _logger;

    public PlaceOrder(ILogger<PlaceOrder> logger) => _logger = logger;

    [Function("PlaceOrder")]
    public async Task<PlaceOrderOutput> Run(
        [HttpTrigger(AuthorizationLevel.Function, "post", Route = "orders")] HttpRequest req)
    {
        PlaceOrderRequest? body;
        try
        {
            body = await req.ReadFromJsonAsync<PlaceOrderRequest>();
        }
        catch (System.Text.Json.JsonException)
        {
            body = null;
        }

        if (body is null
            || string.IsNullOrWhiteSpace(body.CustomerName)
            || !body.CustomerEmail.Contains('@')
            || body.Items.Count == 0
            || body.Items.Any(i => string.IsNullOrWhiteSpace(i.Sku) || i.Quantity <= 0 || i.UnitPrice < 0))
        {
            return new PlaceOrderOutput
            {
                HttpResponse = new BadRequestObjectResult(new
                {
                    error = "customerName, a valid customerEmail and at least one item (sku, quantity > 0, unitPrice >= 0) are required."
                })
            };
        }

        var message = new OrderMessage
        {
            OrderId = Guid.NewGuid().ToString("N"),
            CustomerName = body.CustomerName,
            CustomerEmail = body.CustomerEmail,
            Items = body.Items,
            PlacedAtUtc = DateTime.UtcNow
        };

        _logger.LogInformation("Order {OrderId} accepted, queuing it.", message.OrderId);

        return new PlaceOrderOutput
        {
            QueueMessage = message,
            HttpResponse = new AcceptedResult($"/api/orders/{message.OrderId}", new
            {
                orderId = message.OrderId,
                status = "Accepted"
            })
        };
    }
}

// A function can only have one return value, so we return a class that has two outputs:
// the message for the queue, and the HTTP response for the caller.
public class PlaceOrderOutput
{
    [QueueOutput("orders-queue", Connection = "AzureWebJobsStorage")]
    public OrderMessage? QueueMessage { get; set; }   // null = nothing is queued

    [HttpResult]
    public IActionResult HttpResponse { get; set; } = default!;
}