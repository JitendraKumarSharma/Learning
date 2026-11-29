//using System;
//using System.Collections.Generic;
//using System.Text;

//namespace OrderFunctions.Functions
//{
//    internal class GetOrder
//    {
//    }
//}
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using OrderFunctions.Services;

namespace OrderFunctions.Functions;

public class GetOrder
{
    private readonly OrderRepository _orders;

    public GetOrder(OrderRepository orders) => _orders = orders;

    [Function("GetOrder")]
    public async Task<IActionResult> Run(
        [HttpTrigger(AuthorizationLevel.Function, "get", Route = "orders/{id}")] HttpRequest req,
        string id)
    {
        var order = await _orders.GetAsync(id);
        return order is null
            ? new NotFoundObjectResult(new { error = $"Order {id} not found (it may still be processing)." })
            : new OkObjectResult(order);
    }
}