using Microsoft.AspNetCore.Mvc;
using Order.Api.Services;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace Order.Api.Controllers;

public record CreateOrderRequest(decimal Amount);

[ApiController]
[Route("api")]
public class OrdersController(
    PaymentClient payments,
    CircuitBreakerStateProvider circuit,
    ILogger<OrdersController> logger) : ControllerBase
{
    [HttpPost("orders")]
    public async Task<IActionResult> Create(CreateOrderRequest request, CancellationToken ct)
    {
        if (request.Amount <= 0)
            return BadRequest(new { error = "Amount must be greater than zero" });

        var orderId = Guid.NewGuid().ToString("N")[..8];

        try
        {
            var payment = await payments.PayAsync(new PaymentRequest(orderId, request.Amount), ct);
            return Ok(new { orderId, status = "Paid", payment.TransactionId, circuit = circuit.CircuitState });
        }
        catch (BrokenCircuitException)
        {
            return Unavailable(orderId, "Circuit is open, no further calls to the payment service");
        }
        catch (TimeoutRejectedException)
        {
            return Unavailable(orderId, "Payment service timed out");
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "Payment failed for order {OrderId}", orderId);
            return Unavailable(orderId, "Payment service returned an error or is unreachable");
        }
    }

    [HttpGet("circuit")]
    public IActionResult Circuit() => Ok(new { state = circuit.CircuitState });

    private ObjectResult Unavailable(string orderId, string reason) =>
        StatusCode(StatusCodes.Status503ServiceUnavailable,
            new { orderId, status = "PaymentNotConfirmed", reason, circuit = circuit.CircuitState });
}
