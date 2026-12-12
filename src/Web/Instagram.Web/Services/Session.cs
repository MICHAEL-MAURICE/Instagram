using System.Text.Json;
using Microsoft.JSInterop;

namespace Instagram.Web.Services;

public sealed record AuthInfo(string AccessToken, DateTimeOffset ExpiresAt, Guid UserId, string Username, string DisplayName, bool IsAdmin);

/// <summary>Holds the JWT for this browser tab (persisted in localStorage so a reload stays signed in).</summary>
public sealed class Session(IJSRuntime js)
{
    private const string Key = "ig.auth";
    public AuthInfo? Current { get; private set; }
    public bool IsSignedIn => Current is not null && Current.ExpiresAt > DateTimeOffset.UtcNow;
    public event Action? Changed;

    public async Task LoadAsync()
    {
        if (Current is not null) return;
        var json = await js.InvokeAsync<string?>("ig.storage.get", Key);
        if (json is null) return;
        try { Current = JsonSerializer.Deserialize<AuthInfo>(json); } catch { Current = null; }
        if (Current is not null && Current.ExpiresAt <= DateTimeOffset.UtcNow) Current = null;
    }

    public async Task SetAsync(AuthInfo info)
    {
        Current = info;
        await js.InvokeVoidAsync("ig.storage.set", Key, JsonSerializer.Serialize(info));
        Changed?.Invoke();
    }

    public async Task SignOutAsync()
    {
        Current = null;
        await js.InvokeVoidAsync("ig.storage.remove", Key);
        Changed?.Invoke();
    }

    /// <summary>Reads the role claim from the JWT payload (display only; the server enforces it).</summary>
    public static bool HasAdminRole(string jwt)
    {
        try
        {
            var payload = jwt.Split('.')[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
            if (!doc.RootElement.TryGetProperty("role", out var role)) return false;
            return role.ValueKind == JsonValueKind.Array ? role.EnumerateArray().Any(r => r.GetString() == "admin") : role.GetString() == "admin";
        }
        catch { return false; }
    }
}
