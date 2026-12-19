//using Microsoft.AspNetCore.Http;
//using Microsoft.AspNetCore.Mvc;

//namespace JwtDemo.Controllers
//{
//    [Route("api/[controller]")]
//    [ApiController]
//    public class DemoController : ControllerBase
//    {
//    }
//}
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace JwtDemo.Controllers;

[ApiController]
[Route("api/[controller]")]
public class DemoController : ControllerBase
{
    [AllowAnonymous]
    [HttpGet("public")]
    public IActionResult Public() => Ok("Anyone can see this.");

    [Authorize]
    [HttpGet("me")]
    public IActionResult Me() => Ok(new
    {
        name = User.Identity?.Name,
        roles = User.Claims.Where(c => c.Type.EndsWith("/role")).Select(c => c.Value),
        claims = User.Claims.Select(c => new { c.Type, c.Value })
    });

    [Authorize(Roles = "Admin")]
    [HttpGet("admin")]
    public IActionResult AdminOnly() => Ok("Hello Admin!");

    [Authorize(Policy = "StaffOnly")]
    [HttpGet("staff")]
    public IActionResult Staff() => Ok("Admins and Managers only.");

    [Authorize(Policy = "AdultOnly")]
    [HttpGet("adults")]
    public IActionResult Adults() => Ok("You are 18 or older.");
}