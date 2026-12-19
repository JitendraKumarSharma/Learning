//namespace JwtDemo.Services
//{
//    public class UserStore
//    {
//    }
//}
using System.Collections.Concurrent;
using System.Security.Cryptography;
using JwtDemo.Models;

namespace JwtDemo.Services;

public class UserStore
{
    private readonly List<AppUser> _users =
    [
        new(1, "admin",   "Admin@123",   ["Admin"],   30),
        new(2, "manager", "Manager@123", ["Manager"], 40),
        new(3, "john",    "John@123",    ["User"],    25),
        new(4, "kid",     "Kid@123",     ["User"],    15),
    ];

    private readonly ConcurrentDictionary<string, (int UserId, DateTime Expires)> _refreshTokens = new();

    public AppUser? Validate(string username, string password) =>
        _users.FirstOrDefault(u => u.Username == username && u.Password == password);

    public string CreateRefreshToken(AppUser user)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));
        _refreshTokens[token] = (user.Id, DateTime.UtcNow.AddDays(7));
        return token;
    }

    // One-time use: the old refresh token is removed when it is used
    public AppUser? ConsumeRefreshToken(string token)
    {
        if (_refreshTokens.TryRemove(token, out var entry) && entry.Expires > DateTime.UtcNow)
            return _users.FirstOrDefault(u => u.Id == entry.UserId);
        return null;
    }

    public void Revoke(string token) => _refreshTokens.TryRemove(token, out _);
}