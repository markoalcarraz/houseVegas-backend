using System.Security.Cryptography;
using System.Text;
using HouseVegas.Api;
using MySqlConnector;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Default")
    ?? throw new InvalidOperationException("Falta ConnectionStrings:Default");
var apiKey = builder.Configuration["ApiKey"];
if (string.IsNullOrWhiteSpace(apiKey)) throw new InvalidOperationException("Falta ApiKey");
var apiKeyBytes = Encoding.UTF8.GetBytes(apiKey);

builder.Services.AddSingleton(new MySqlDataSource(connectionString));

var app = builder.Build();

await Db.EnsureSchemaAsync(connectionString);

// ponytail: one shared API key per installation; replaced by JWT + roles in H6.
app.Use(async (ctx, next) =>
{
    if (ctx.Request.Path.StartsWithSegments("/api"))
    {
        var sent = Encoding.UTF8.GetBytes(ctx.Request.Headers["X-Api-Key"].ToString());
        if (!CryptographicOperations.FixedTimeEquals(sent, apiKeyBytes))
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
    }
    await next();
});

app.MapGet("/health", () => Results.Ok(new { ok = true }));
Sync.Map(app);

app.Run();

public partial class Program;
