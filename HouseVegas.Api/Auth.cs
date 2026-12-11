using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using MySqlConnector;

namespace HouseVegas.Api;

public record LoginRequest(string Username, string Password);
public record LoginResponse(string Token, string Username, string Role, DateTime ExpiresAt);
public record UserDto(string Id, string Username, string Role, bool Active);
public record CreateUserRequest(string Username, string Password, string Role);
public record UpdateUserRequest(string? Password, string? Role, bool? Active);

/// <summary>PBKDF2-SHA256 (OWASP 2023 iterations). Format: pbkdf2$iterations$salt$hash.</summary>
public static class Passwords
{
    const int Iterations = 600_000;

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool Verify(string password, string stored)
    {
        var p = stored.Split('$');
        if (p.Length != 4 || p[0] != "pbkdf2") return false;
        var expected = Convert.FromBase64String(p[3]);
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromBase64String(p[2]), int.Parse(p[1]),
            HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }
}

public static class Auth
{
    public const string Admin = "admin";
    public const string Operator = "operator";
    public const string LoginRateLimit = "login";
    static readonly string[] Roles = [Admin, Operator];
    // ponytail: long-lived token because the app works offline for days; deactivation is enforced per request.
    static readonly TimeSpan TokenLifetime = TimeSpan.FromDays(7);

    public static SymmetricSecurityKey SigningKey(IConfiguration config)
    {
        var key = config["Jwt:Key"];
        if (string.IsNullOrEmpty(key) || Encoding.UTF8.GetByteCount(key) < 32)
            throw new InvalidOperationException("Jwt:Key debe tener al menos 32 caracteres");
        return new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key));
    }

    /// <summary>Creates the first admin from config (Admin:Username / Admin:Password) when there are no users.</summary>
    public static async Task EnsureAdminAsync(MySqlDataSource ds, IConfiguration config)
    {
        await using var conn = await ds.OpenConnectionAsync();
        if (Convert.ToInt64(await new MySqlCommand("SELECT COUNT(*) FROM users", conn).ExecuteScalarAsync()) > 0) return;
        var username = config["Admin:Username"] ?? "admin";
        var password = config["Admin:Password"];
        if (string.IsNullOrWhiteSpace(password) || password.Length < 8)
            throw new InvalidOperationException("No hay usuarios: define Admin:Password (mínimo 8 caracteres) para crear el administrador inicial");
        await InsertUserAsync(conn, username, password, Admin);
    }

    /// <summary>Rejects tokens of users that were deactivated or whose role changed since login.</summary>
    public static async Task<bool> IsStillValidAsync(MySqlDataSource ds, ClaimsPrincipal principal)
    {
        var id = principal.FindFirstValue(JwtRegisteredClaimNames.Sub);
        var role = principal.FindFirstValue("role");
        await using var conn = await ds.OpenConnectionAsync();
        await using var cmd = new MySqlCommand("SELECT role FROM users WHERE id = @id AND active", conn);
        cmd.Parameters.AddWithValue("@id", id);
        return await cmd.ExecuteScalarAsync() is string current && current == role;
    }

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapPost("/api/auth/login", async (LoginRequest req, MySqlDataSource ds, IConfiguration config) =>
        {
            await using var conn = await ds.OpenConnectionAsync();
            await using var cmd = new MySqlCommand("SELECT id, password_hash, role FROM users WHERE username = @u AND active", conn);
            cmd.Parameters.AddWithValue("@u", req.Username?.Trim() ?? "");
            await using var r = await cmd.ExecuteReaderAsync();
            if (!await r.ReadAsync() || !Passwords.Verify(req.Password ?? "", r.GetString(1)))
                return Results.Problem("Usuario o contraseña incorrectos", statusCode: StatusCodes.Status401Unauthorized);

            var (id, role) = (r.GetString(0), r.GetString(2));
            var expires = DateTime.UtcNow.Add(TokenLifetime);
            var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Claims = new Dictionary<string, object>
                {
                    [JwtRegisteredClaimNames.Sub] = id,
                    ["name"] = req.Username!.Trim(),
                    ["role"] = role,
                },
                Expires = expires,
                SigningCredentials = new SigningCredentials(SigningKey(config), SecurityAlgorithms.HmacSha256),
            });
            return Results.Ok(new LoginResponse(token, req.Username!.Trim(), role, expires));
        }).RequireRateLimiting(LoginRateLimit);

        var users = app.MapGroup("/api/users").RequireAuthorization(p => p.RequireRole(Admin));

        users.MapGet("/", async (MySqlDataSource ds) =>
        {
            await using var conn = await ds.OpenConnectionAsync();
            await using var r = await new MySqlCommand("SELECT id, username, role, active FROM users ORDER BY username", conn)
                .ExecuteReaderAsync();
            var list = new List<UserDto>();
            while (await r.ReadAsync()) list.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetBoolean(3)));
            return list;
        });

        users.MapPost("/", async (CreateUserRequest req, MySqlDataSource ds) =>
        {
            var username = req.Username?.Trim() ?? "";
            if (username.Length is < 3 or > 40) return Results.BadRequest("El usuario debe tener entre 3 y 40 caracteres");
            if (ValidatePassword(req.Password) is { } pe) return Results.BadRequest(pe);
            if (!Roles.Contains(req.Role)) return Results.BadRequest("Rol inválido");
            await using var conn = await ds.OpenConnectionAsync();
            try
            {
                return Results.Ok(await InsertUserAsync(conn, username, req.Password, req.Role));
            }
            catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.DuplicateKeyEntry)
            {
                return Results.Conflict("Ese usuario ya existe");
            }
        });

        users.MapPut("/{id}", async (string id, UpdateUserRequest req, ClaimsPrincipal me, MySqlDataSource ds) =>
        {
            var self = me.FindFirstValue(JwtRegisteredClaimNames.Sub) == id;
            if (self && (req.Active == false || (req.Role is not null && req.Role != Admin)))
                return Results.BadRequest("No puedes desactivarte ni quitarte el rol de administrador");
            if (req.Role is not null && !Roles.Contains(req.Role)) return Results.BadRequest("Rol inválido");
            if (req.Password is not null && ValidatePassword(req.Password) is { } pe) return Results.BadRequest(pe);

            await using var conn = await ds.OpenConnectionAsync();
            await using var cmd = new MySqlCommand(
                "UPDATE users SET password_hash = COALESCE(@p, password_hash), role = COALESCE(@r, role), " +
                "active = COALESCE(@a, active) WHERE id = @id", conn);
            cmd.Parameters.AddWithValue("@p", req.Password is null ? null : Passwords.Hash(req.Password));
            cmd.Parameters.AddWithValue("@r", req.Role);
            cmd.Parameters.AddWithValue("@a", req.Active);
            cmd.Parameters.AddWithValue("@id", id);
            return await cmd.ExecuteNonQueryAsync() == 0 ? Results.NotFound() : Results.NoContent();
        });
    }

    static string? ValidatePassword(string? p) =>
        p is null || p.Length < 8 ? "La contraseña debe tener al menos 8 caracteres" : null;

    static async Task<UserDto> InsertUserAsync(MySqlConnection conn, string username, string password, string role)
    {
        var id = Guid.NewGuid().ToString();
        await using var cmd = new MySqlCommand(
            "INSERT INTO users (id, username, password_hash, role) VALUES (@id, @u, @h, @r)", conn);
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@u", username);
        cmd.Parameters.AddWithValue("@h", Passwords.Hash(password));
        cmd.Parameters.AddWithValue("@r", role);
        await cmd.ExecuteNonQueryAsync();
        return new(id, username, role, true);
    }
}
