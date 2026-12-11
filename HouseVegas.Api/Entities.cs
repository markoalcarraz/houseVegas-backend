using System.Text.Json;

namespace HouseVegas.Api;

public enum ColKind { Text, Int, Bool, Time }

/// <summary>Maps a camelCase JSON field from the app to a snake_case column.</summary>
public record Col(string Json, string Name, ColKind Kind, bool Nullable = false);

public record EntityDef(string Name, Col[] Cols, Func<IReadOnlyDictionary<string, object?>, string?> Validate)
{
    public string Table => Name;
}

public class BadPayloadException(string message) : Exception(message);

/// <summary>
/// Sync-able entities. Only those listed here are accepted by /api/sync.
/// Validation mirrors app/lib/domain/rules.dart; the server is authoritative.
/// </summary>
public static class Entities
{
    public const int FloorCount = 6;
    static readonly string[] RoomBlocks = ["cleaningOrTurnover", "maintenance", "outOfService"];

    static readonly Col[] Common =
    [
        new("id", "id", ColKind.Text),
        new("createdAt", "created_at", ColKind.Time),
        new("updatedAt", "updated_at", ColKind.Time),
        new("deletedAt", "deleted_at", ColKind.Time, Nullable: true),
    ];

    public static readonly EntityDef Rooms = new("rooms",
    [
        .. Common,
        new("floor", "floor", ColKind.Int),
        new("code", "code", ColKind.Text),
        new("type", "type", ColKind.Text),
        new("monthlyRateCents", "monthly_rate_cents", ColKind.Int, Nullable: true),
        new("nightlyRateCents", "nightly_rate_cents", ColKind.Int, Nullable: true),
        new("hourlyRateCents", "hourly_rate_cents", ColKind.Int, Nullable: true),
        new("blockStatus", "block_status", ColKind.Text, Nullable: true),
        new("notes", "notes", ColKind.Text),
    ], ValidateRoom);

    public static readonly IReadOnlyDictionary<string, EntityDef> ByName =
        new[] { Rooms }.ToDictionary(e => e.Name);

    public static string? ValidateRoom(IReadOnlyDictionary<string, object?> v)
    {
        var floor = (long)v["floor"]!;
        if (floor is < 1 or > FloorCount) return $"El piso debe estar entre 1 y {FloorCount}";
        var code = (string)v["code"]!;
        if (string.IsNullOrWhiteSpace(code) || code != code.Trim()) return "Código de habitación inválido";
        if (new[] { "monthlyRateCents", "nightlyRateCents", "hourlyRateCents" }.Any(k => v[k] is long r && r < 0))
            return "Las tarifas no pueden ser negativas";
        if (v["blockStatus"] is string b && !RoomBlocks.Contains(b)) return "Estado de bloqueo inválido";
        return null;
    }

    /// <summary>Reads and type-checks every column from the app payload (trust boundary).</summary>
    public static Dictionary<string, object?> ReadPayload(EntityDef e, JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object) throw new BadPayloadException("Payload inválido");
        var values = new Dictionary<string, object?>();
        foreach (var c in e.Cols)
        {
            if (!payload.TryGetProperty(c.Json, out var j) || j.ValueKind == JsonValueKind.Null)
            {
                values[c.Json] = c.Nullable ? null : throw new BadPayloadException($"Falta el campo {c.Json}");
                continue;
            }
            values[c.Json] = c.Kind switch
            {
                ColKind.Text when j.ValueKind == JsonValueKind.String => j.GetString(),
                ColKind.Int when j.ValueKind == JsonValueKind.Number && j.TryGetInt64(out var l) => l,
                ColKind.Bool when j.ValueKind is JsonValueKind.True or JsonValueKind.False => j.GetBoolean(),
                ColKind.Time when j.ValueKind == JsonValueKind.Number && j.TryGetInt64(out var ms)
                                  && ms is >= 0 and < 253402300800000 => DateTime.UnixEpoch.AddMilliseconds(ms),
                _ => throw new BadPayloadException($"Tipo inválido en {c.Json}"),
            };
        }
        return values;
    }

    /// <summary>DB value -> JSON value in the app's format (times as epoch millis).</summary>
    public static object? ToJson(Col c, object dbValue) => dbValue is DBNull ? null : c.Kind switch
    {
        ColKind.Time => new DateTimeOffset(DateTime.SpecifyKind((DateTime)dbValue, DateTimeKind.Utc)).ToUnixTimeMilliseconds(),
        ColKind.Int => Convert.ToInt64(dbValue),
        ColKind.Bool => Convert.ToBoolean(dbValue),
        _ => dbValue,
    };
}
