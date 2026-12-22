using Microsoft.AspNetCore.Mvc;

namespace Payment.Api.Controllers;

[ApiController]
[Route("api/payments")]
public class PaymentsController(SimulatorState state, ILogger<PaymentsController> logger) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Pay(
        PaymentRequest request,
        [FromHeader(Name = "Idempotency-Key")] string idempotencyKey,
        CancellationToken ct)
    {
        state.CountRequest();
        logger.LogInformation("Payment request for order {OrderId}, mode {Mode}", request.OrderId, state.Mode);

        if (state.Mode == SimulatorMode.Failing)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "Payment provider is down" });

        if (state.Mode == SimulatorMode.Slow)
            await Task.Delay(TimeSpan.FromSeconds(10), ct);

        var result = state.Processed.GetOrAdd(idempotencyKey,
            _ => new PaymentResult(Guid.NewGuid().ToString("N"), request.OrderId, request.Amount));

        return Ok(result);
    }
}
