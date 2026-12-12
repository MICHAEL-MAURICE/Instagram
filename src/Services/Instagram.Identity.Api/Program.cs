using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;
using Instagram.BuildingBlocks.Hosting;
using Instagram.BuildingBlocks.Messaging;
using Instagram.BuildingBlocks.Outbox;
using Instagram.BuildingBlocks.Security;
using Instagram.Contracts;
using Instagram.Identity.Api;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("identity-api");

builder.Services.AddDbContext<IdentityDb>(o => o.UseNpgsql(builder.Configuration.GetConnectionString("Identity"),
    // No retrying execution strategy: writes use explicit transactions (entity + outbox row), which a
    // retrying strategy cannot replay safely. Transient failures surface to the caller, who retries idempotently.
    npg => npg.MigrationsHistoryTable("__ef_migrations", "identity")));
builder.Services.AddIdentityCore<AppUser>(o =>
    {
        o.Password.RequiredLength = 8;
        o.Password.RequireNonAlphanumeric = false;
        o.User.RequireUniqueEmail = true;
        o.User.AllowedUserNameCharacters = "abcdefghijklmnopqrstuvwxyz0123456789._";
        o.Lockout.MaxFailedAccessAttempts = 5;
        o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
        o.Lockout.AllowedForNewUsers = true;
    })
    .AddRoles<IdentityRole<Guid>>()
    .AddEntityFrameworkStores<IdentityDb>();
builder.Services.AddSingleton<TokenService>();
builder.Services.AddRabbitMqMessaging(builder.Configuration);
builder.Services.AddHostedService<OutboxRelay<IdentityDb>>();
builder.Services.AddHealthChecks().AddDbContextCheck<IdentityDb>("postgres", tags: ["ready"]);

var app = builder.Build();
app.MapServiceDefaults();
app.UseAuthentication();
app.UseAuthorization();

await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<IdentityDb>();
    await RetryStartup.RunAsync(() => db.Database.MigrateAsync(), app.Logger, "identity migrations");
    await Seed.EnsureAdminAsync(scope.ServiceProvider, app.Configuration, app.Logger);
}

var auth = app.MapGroup("/api/auth");

auth.MapPost("/register", async (RegisterRequest req, UserManager<AppUser> users, IdentityDb db, TokenService tokens, ILogger<Program> log) =>
{
    var errors = req.Validate();
    if (errors.Count > 0) return Results.ValidationProblem(errors);
    var user = new AppUser
    {
        Id = Guid.CreateVersion7(), UserName = req.Username.ToLowerInvariant(), Email = req.Email,
        DisplayName = req.DisplayName ?? req.Username, CreatedAt = DateTimeOffset.UtcNow
    };
    // User row + UserRegistered outbox row commit atomically.
    await using var tx = await db.Database.BeginTransactionAsync();
    try
    {
        var result = await users.CreateAsync(user, req.Password);
        if (!result.Succeeded)
        {
            log.LogInformation("audit: registration rejected for {Username}: {Errors}", req.Username, string.Join(',', result.Errors.Select(e => e.Code)));
            return result.Errors.Any(e => e.Code is "DuplicateUserName" or "DuplicateEmail")
                ? Results.Problem("username or email already taken", statusCode: StatusCodes.Status409Conflict)
                : Results.ValidationProblem(result.Errors.GroupBy(e => e.Code).ToDictionary(g => g.Key, g => g.Select(e => e.Description).ToArray()));
        }
        db.AddOutboxEvent(new UserRegistered(user.Id, user.UserName!, user.DisplayName, user.CreatedAt), "identity-api");
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }
    catch (Exception ex) when (UniqueViolation.Is(ex))
    {
        // Two concurrent registrations both pass Identity's "name free?" pre-check; the unique index decides.
        // Found by the E2E concurrency test (previously surfaced as HTTP 500).
        log.LogInformation("audit: registration lost a uniqueness race for {Username}", req.Username);
        return Results.Problem("username or email already taken", statusCode: StatusCodes.Status409Conflict);
    }
    log.LogInformation("audit: user registered {UserId} {Username}", user.Id, user.UserName);
    var (token, exp) = tokens.Issue(user, []);
    return Results.Ok(new AuthResponse(token, exp, user.Id, user.UserName!, user.DisplayName));
});

auth.MapPost("/login", async (LoginRequest req, UserManager<AppUser> users, TokenService tokens, ILogger<Program> log) =>
{
    var user = await users.FindByNameAsync(req.Username.ToLowerInvariant());
    if (user is null) { log.LogWarning("audit: login failed (unknown user) {Username}", req.Username); return Results.Unauthorized(); }
    if (await users.IsLockedOutAsync(user)) { log.LogWarning("audit: login blocked (locked out) {UserId}", user.Id); return Results.StatusCode(423); }
    if (!await users.CheckPasswordAsync(user, req.Password))
    {
        await users.AccessFailedAsync(user);
        log.LogWarning("audit: login failed (bad password) {UserId}", user.Id);
        return Results.Unauthorized();
    }
    await users.ResetAccessFailedCountAsync(user);
    var roles = await users.GetRolesAsync(user);
    var (token, exp) = tokens.Issue(user, roles);
    log.LogInformation("audit: login succeeded {UserId}", user.Id);
    return Results.Ok(new AuthResponse(token, exp, user.Id, user.UserName!, user.DisplayName));
});

auth.MapGet("/me", (System.Security.Claims.ClaimsPrincipal p) =>
    Results.Ok(new { userId = p.GetUserId(), username = p.GetUsername(), roles = p.FindAll("role").Select(c => c.Value) }))
    .RequireAuthorization();

app.Run();

public sealed record RegisterRequest(string Username, string Email, string Password, string? DisplayName)
{
    private static readonly Regex UsernamePattern = new("^[a-z0-9._]{3,30}$", RegexOptions.Compiled);

    public Dictionary<string, string[]> Validate()
    {
        var e = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(Username) || !UsernamePattern.IsMatch(Username.ToLowerInvariant())) e["username"] = ["3-30 chars: a-z 0-9 . _"];
        if (string.IsNullOrWhiteSpace(Email) || !new EmailAddressAttribute().IsValid(Email)) e["email"] = ["invalid email"];
        if (string.IsNullOrEmpty(Password) || Password.Length < 8 || Password.Length > 128) e["password"] = ["8-128 chars"];
        if (DisplayName is { Length: > 64 }) e["displayName"] = ["max 64 chars"];
        return e;
    }
}

public sealed record LoginRequest(string Username, string Password);
public sealed record AuthResponse(string AccessToken, DateTimeOffset ExpiresAt, Guid UserId, string Username, string DisplayName);

internal static class Seed
{
    public static async Task EnsureAdminAsync(IServiceProvider sp, IConfiguration cfg, ILogger log)
    {
        var username = cfg["Admin:Username"];
        var password = cfg["Admin:Password"];
        if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password)) return;
        var roles = sp.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        if (!await roles.RoleExistsAsync("admin")) await roles.CreateAsync(new IdentityRole<Guid>("admin") { Id = Guid.CreateVersion7() });
        var users = sp.GetRequiredService<UserManager<AppUser>>();
        if (await users.FindByNameAsync(username) is not null) return;
        var db = sp.GetRequiredService<IdentityDb>();
        var user = new AppUser { Id = Guid.CreateVersion7(), UserName = username, Email = $"{username}@example.invalid", DisplayName = "Administrator", CreatedAt = DateTimeOffset.UtcNow };
        await using var tx = await db.Database.BeginTransactionAsync();
        var r = await users.CreateAsync(user, password);
        if (!r.Succeeded) { log.LogWarning("Admin seed failed: {Errors}", string.Join(',', r.Errors.Select(e => e.Code))); return; }
        await users.AddToRoleAsync(user, "admin");
        db.AddOutboxEvent(new UserRegistered(user.Id, user.UserName!, user.DisplayName, user.CreatedAt), "identity-api");
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        log.LogInformation("audit: admin user seeded {UserId}", user.Id);
    }
}

internal static class UniqueViolation
{
    public static bool Is(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
            if (e is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation }) return true;
        return false;
    }
}
