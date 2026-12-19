//namespace JwtDemo.Models
//{
//    public class AppUser
//    {

//    }
//}
namespace JwtDemo.Models;

public record AppUser(int Id, string Username, string Password, string[] Roles, int Age);