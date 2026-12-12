using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Instagram.LoadGenerator;

/// <summary>
/// Mints HS256 access tokens with the same claims the identity service issues, using the LOCAL dev
/// signing key from .env. This lets the load generator act as millions of logical users without
/// creating millions of Postgres accounts. Never used with production keys.
/// </summary>
public sealed class TokenMinter(string signingKey, string issuer = "instagram-identity", string audience = "instagram-api")
{
    private readonly byte[] _key = Encoding.UTF8.GetBytes(signingKey);

    public string Mint(Guid userId, string username, bool admin = false, TimeSpan? lifetime = null)
    {
        var now = DateTimeOffset.UtcNow;
        var header = B64(JsonSerializer.SerializeToUtf8Bytes(new { alg = "HS256", typ = "JWT" }));
        var claims = new Dictionary<string, object>
        {
            ["sub"] = userId.ToString(), ["unique_name"] = username, ["name"] = username, ["jti"] = Guid.NewGuid().ToString("N"),
            ["iss"] = issuer, ["aud"] = audience, ["nbf"] = now.AddMinutes(-1).ToUnixTimeSeconds(), ["iat"] = now.ToUnixTimeSeconds(),
            ["exp"] = now.Add(lifetime ?? TimeSpan.FromHours(6)).ToUnixTimeSeconds()
        };
        if (admin) claims["role"] = "admin";
        var payload = B64(JsonSerializer.SerializeToUtf8Bytes(claims));
        var sig = B64(HMACSHA256.HashData(_key, Encoding.ASCII.GetBytes(header + "." + payload)));
        return $"{header}.{payload}.{sig}";
    }

    private static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Reads JWT_SIGNING_KEY from a dotenv file (the local, generated dev secret).</summary>
    public static TokenMinter FromDotEnv(string path)
    {
        foreach (var line in File.ReadLines(path))
            if (line.StartsWith("JWT_SIGNING_KEY=", StringComparison.Ordinal)) return new TokenMinter(line["JWT_SIGNING_KEY=".Length..].Trim());
        throw new InvalidOperationException($"JWT_SIGNING_KEY not found in {path}");
    }
}
