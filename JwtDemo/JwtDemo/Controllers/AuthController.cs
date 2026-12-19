//using Microsoft.AspNetCore.Http;
//using Microsoft.AspNetCore.Mvc;

//namespace JwtDemo.Controllers
//{
//    [Route("api/[controller]")]
//    [ApiController]
//    public class AuthController : ControllerBase
//    {
//    }
//}
using JwtDemo.Models;
using JwtDemo.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace JwtDemo.Controllers;

[ApiController]
[Route("api/[controller]")]
public class AuthController(UserStore users, TokenService tokens) : ControllerBase
{
    [HttpPost("login")]
    public IActionResult Login(LoginRequest request)
    {
        var user = users.Validate(request.Username, request.Password);
        if (user is null) return Unauthorized(new { message = "Invalid username or password" });
        return Ok(Issue(user));
    }

    [HttpPost("refresh")]
    public IActionResult Refresh(RefreshRequest request)
    {
        var user = users.ConsumeRefreshToken(request.RefreshToken);
        if (user is null) return Unauthorized(new { message = "Invalid or expired refresh token" });
        return Ok(Issue(user));
    }

    [Authorize]
    [HttpPost("logout")]
    public IActionResult Logout(RefreshRequest request)
    {
        users.Revoke(request.RefreshToken);
        return Ok(new { message = "Logged out" });
    }

    private TokenResponse Issue(AppUser user) =>
        new(tokens.CreateAccessToken(user), users.CreateRefreshToken(user), tokens.AccessTokenMinutes * 60);
}