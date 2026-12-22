using Microsoft.AspNetCore.Mvc;

namespace Payment.Api.Controllers;

[ApiController]
[Route("api/simulator")]
public class SimulatorController(SimulatorState state) : ControllerBase
{
    [HttpGet]
    public IActionResult Get() => Ok(new { state.Mode, state.RequestsReceived });

    [HttpPut("mode/{mode}")]
    public IActionResult SetMode(SimulatorMode mode)
    {
        state.Mode = mode;
        return Get();
    }

    [HttpPost("reset-count")]
    public IActionResult ResetCount()
    {
        state.ResetCount();
        return Get();
    }
}
