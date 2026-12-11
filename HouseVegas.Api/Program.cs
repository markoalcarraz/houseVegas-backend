using System.Threading.RateLimiting;
using HouseVegas.Api;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using MySqlConnector;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

var connectionString = config.GetConnectionString("Default")
    ?? throw new InvalidOperationException("Falta ConnectionStrings:Default");
var signingKey = Auth.SigningKey(config);

builder.Services.AddSingleton(new MySqlDataSource(connectionString));

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
{
    o.MapInboundClaims = false;
    o.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = false,
        ValidateAudience = false,
        IssuerSigningKey = signingKey,
        NameClaimType = "name",
        RoleClaimType = "role",
    };
    o.Events = new JwtBearerEvents
    {
        OnTokenValidated = async ctx =>
        {
            var ds = ctx.HttpContext.RequestServices.GetRequiredService<MySqlDataSource>();
            if (!await Auth.IsStillValidAsync(ds, ctx.Principal!)) ctx.Fail("Usuario desactivado o rol cambiado");
        },
    };
});
builder.Services.AddAuthorization();

// Brute-force guard on login: 10 attempts per minute per IP.
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy(Auth.LoginRateLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
});

// Web client (Flutter web). Bearer tokens, no cookies, so origins only need to be listed.
var origins = config.GetSection("Cors:Origins").Get<string[]>() ?? [];
builder.Services.AddCors(o => o.AddDefaultPolicy(p =>
{
    if (origins.Contains("*")) p.AllowAnyOrigin(); else p.WithOrigins(origins);
    p.AllowAnyHeader().AllowAnyMethod();
}));

var app = builder.Build();

await Db.EnsureSchemaAsync(connectionString);
await Auth.EnsureAdminAsync(app.Services.GetRequiredService<MySqlDataSource>(), config);

app.UseCors();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health", () => Results.Ok(new { ok = true }));
Auth.Map(app);
Sync.Map(app);

app.Run();

public partial class Program;
