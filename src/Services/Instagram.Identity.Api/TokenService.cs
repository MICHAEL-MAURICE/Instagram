using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Instagram.BuildingBlocks.Security;
using Microsoft.IdentityModel.Tokens;

namespace Instagram.Identity.Api;

public sealed class TokenService(JwtOptions options)
{
    public (string Token, DateTimeOffset ExpiresAt) Issue(AppUser user, IEnumerable<string> roles)
    {
        var expires = DateTimeOffset.UtcNow.AddMinutes(options.AccessTokenMinutes);
        var claims = new List<Claim>
        {
            new("sub", user.Id.ToString()),
            new("unique_name", user.UserName!),
            new("jti", Guid.NewGuid().ToString("N")),
            new("name", user.DisplayName)
        };
        claims.AddRange(roles.Select(r => new Claim("role", r)));
        var creds = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(options.SigningKey)), SecurityAlgorithms.HmacSha256);
        var jwt = new JwtSecurityToken(options.Issuer, options.Audience, claims, DateTime.UtcNow, expires.UtcDateTime, creds);
        return (new JwtSecurityTokenHandler().WriteToken(jwt), expires);
    }
}
