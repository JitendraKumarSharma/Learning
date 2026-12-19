//namespace JwtDemo.Models
//{
//    public class AuthDtos
//    {
//    }
//}
namespace JwtDemo.Models;

public record LoginRequest(string Username, string Password);
public record RefreshRequest(string RefreshToken);
public record TokenResponse(string AccessToken, string RefreshToken, int ExpiresInSeconds);