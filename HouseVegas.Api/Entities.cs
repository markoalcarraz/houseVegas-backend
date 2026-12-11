using System.Text.Json;
using MySqlConnector;

namespace HouseVegas.Api;

public enum ColKind { Text, Int, Bool, Time }

/// <summary>Maps a camelCase JSON field from the app to a snake_case column.</summary>
public record Col(string Json, string Name, ColKind Kind, bool Nullable = false);

/// <summary>Everything a server rule may need while the row is locked inside the push transaction.</summary>
public record WriteContext(
    MySqlConnection Conn,
    MySqlTransaction Tx,
    string Id,
    Dictionary<string, object?> Values,
    Dictionary<string, object?>? Existing,
    bool IsAdmin,
    bool IsDelete);

/// <param name="Rule">Returns an error message (-> "rejected") or null.</param>
/// <param name="AppendOnly">Ledger rows: insert once; afterwards only <paramref name="Mutable"/> fields may change.</param>
public record EntityDef(string Name, Col[] Cols, Func<WriteContext, Task<string?>>? Rule = null, bool AppendOnly = false,
    string[]? Mutable = null)
{
    public string Table => Name;
}

public class BadPayloadException(string message) : Exception(message);

/// <summary>
/// Sync-able entities and their server rules. The server is authoritative; the app mirrors these
/// rules in lib/domain/rules.dart for offline UX. Enum values and ranges are also enforced by CHECKs
/// in database/schema.sql.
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
    ], RoomRule);

    public static readonly EntityDef Occupants = new("occupants",
    [
        .. Common,
        new("fullName", "full_name", ColKind.Text),
        new("docType", "doc_type", ColKind.Text),
        new("docNumber", "doc_number", ColKind.Text),
        new("phone", "phone", ColKind.Text),
        new("email", "email", ColKind.Text),
    ], ctx => Task.FromResult(
        string.IsNullOrWhiteSpace((string)ctx.Values["fullName"]!) || string.IsNullOrWhiteSpace((string)ctx.Values["docNumber"]!)
            ? "Nombre y documento son obligatorios"
            : null));

    public static readonly EntityDef Contracts = new("contracts",
    [
        .. Common,
        new("roomId", "room_id", ColKind.Text),
        new("occupantId", "occupant_id", ColKind.Text),
        new("status", "status", ColKind.Text),
        new("billingCycle", "billing_cycle", ColKind.Text),
        new("startAt", "start_at", ColKind.Time),
        new("endAt", "end_at", ColKind.Time, Nullable: true),
        new("rateCents", "rate_cents", ColKind.Int),
        new("depositCents", "deposit_cents", ColKind.Int),
        new("checkedInAt", "checked_in_at", ColKind.Time, Nullable: true),
        new("checkedOutAt", "checked_out_at", ColKind.Time, Nullable: true),
        new("dueDay", "due_day", ColKind.Int, Nullable: true),
    ], ContractRule);

    public static readonly EntityDef Charges = new("charges",
    [
        .. Common,
        new("contractId", "contract_id", ColKind.Text),
        new("type", "type", ColKind.Text),
        new("period", "period", ColKind.Text),
        new("amountCents", "amount_cents", ColKind.Int),
        new("dueDate", "due_date", ColKind.Time, Nullable: true),
        new("description", "description", ColKind.Text),
        new("voidsChargeId", "voids_charge_id", ColKind.Text, Nullable: true),
    ], ctx => LedgerRule(ctx, "charges", "voidsChargeId", "voids_charge_id"), AppendOnly: true, Mutable: ["dueDate"]);

    public static readonly EntityDef Payments = new("payments",
    [
        .. Common,
        new("contractId", "contract_id", ColKind.Text),
        new("amountCents", "amount_cents", ColKind.Int),
        new("method", "method", ColKind.Text),
        new("paidAt", "paid_at", ColKind.Time),
        new("reference", "reference", ColKind.Text),
        new("voidsPaymentId", "voids_payment_id", ColKind.Text, Nullable: true),
        new("chargeId", "charge_id", ColKind.Text, Nullable: true),
    ], PaymentRule, AppendOnly: true);

    public static readonly EntityDef MeterReadings = new("meter_readings",
    [
        .. Common,
        new("roomId", "room_id", ColKind.Text),
        new("meter", "meter", ColKind.Text),
        new("valueMilli", "value_milli", ColKind.Int),
        new("readAt", "read_at", ColKind.Time),
    ], MeterRule);

    public static readonly EntityDef MaintenanceTickets = new("maintenance_tickets",
    [
        .. Common,
        new("roomId", "room_id", ColKind.Text),
        new("title", "title", ColKind.Text),
        new("description", "description", ColKind.Text),
        new("priority", "priority", ColKind.Text),
        new("status", "status", ColKind.Text),
        new("blocksRoom", "blocks_room", ColKind.Bool),
        new("resolvedAt", "resolved_at", ColKind.Time, Nullable: true),
    ], ctx => Task.FromResult(string.IsNullOrWhiteSpace((string)ctx.Values["title"]!) ? "El título es obligatorio" : null));

    /// <summary>Order matters only for readability; pull merges by version.</summary>
    public static readonly IReadOnlyDictionary<string, EntityDef> ByName =
        new[] { Rooms, Occupants, Contracts, Charges, Payments, MeterReadings, MaintenanceTickets }.ToDictionary(e => e.Name);

    // ---------------- rules ----------------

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

    static async Task<string?> RoomRule(WriteContext ctx)
    {
        // Operators may only change the manual block (cleaning done, maintenance, ...).
        if (!ctx.IsAdmin && (ctx.Existing is null || ctx.IsDelete || ChangedExcept(ctx, Rooms, "blockStatus", "updatedAt")))
            return "Solo un administrador puede crear, editar o eliminar habitaciones";
        if (ctx.IsDelete)
        {
            var open = await CountAsync(ctx,
                "SELECT COUNT(*) FROM contracts WHERE room_id = @id AND deleted_at IS NULL AND status IN ('reserved','active')",
                ("@id", ctx.Id));
            return open > 0 ? "La habitación tiene un contrato o reserva vigente" : null;
        }
        return ValidateRoom(ctx.Values);
    }

    static async Task<string?> ContractRule(WriteContext ctx)
    {
        if (ctx.IsDelete) return "Los contratos no se eliminan; cancélalos";
        var v = ctx.Values;
        var start = (DateTime)v["startAt"]!;
        var end = (DateTime?)v["endAt"];
        var status = (string)v["status"]!;
        if (end is not null && end <= start) return "La fecha de fin debe ser posterior al inicio";
        if ((string)v["billingCycle"]! != "monthly" && end is null) return "Las estadías por noche u hora requieren fecha de fin";
        if (v["dueDay"] is long dd && dd is < 1 or > 31) return "El día de pago debe estar entre 1 y 31";
        if (status is not ("reserved" or "active")) return null;

        // Lock the room: serializes every contract write for it, so overlap checks can't race.
        string? block = null;
        bool exists = false, deleted = false;
        await using (var cmd = new MySqlCommand("SELECT block_status, deleted_at FROM rooms WHERE id = @r FOR UPDATE", ctx.Conn, ctx.Tx))
        {
            cmd.Parameters.AddWithValue("@r", v["roomId"]);
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync()) (exists, block, deleted) = (true, r.IsDBNull(0) ? null : r.GetString(0), !r.IsDBNull(1));
        }
        if (!exists || deleted) return "La habitación no existe";

        var statusChanged = ctx.Existing?["status"] as string != status;
        if (statusChanged && block is "maintenance" or "outOfService")
            return "La habitación está bloqueada por mantenimiento o fuera de servicio";

        if (status == "active" && await CountAsync(ctx,
                "SELECT COUNT(*) FROM contracts WHERE room_id = @r AND id <> @id AND deleted_at IS NULL AND status = 'active'",
                ("@r", v["roomId"]), ("@id", ctx.Id)) > 0)
            return "La habitación ya está ocupada";

        var overlaps = await CountAsync(ctx,
            "SELECT COUNT(*) FROM contracts WHERE room_id = @r AND id <> @id AND deleted_at IS NULL " +
            "AND status IN ('reserved','active') " +
            "AND start_at < COALESCE(@end, '9999-12-31') AND COALESCE(end_at, '9999-12-31') > @start",
            ("@r", v["roomId"]), ("@id", ctx.Id), ("@start", start), ("@end", end));
        return overlaps > 0 ? "Se superpone con otro contrato o reserva de la habitación" : null;
    }

    static async Task<string?> PaymentRule(WriteContext ctx)
    {
        if (await LedgerRule(ctx, "payments", "voidsPaymentId", "voids_payment_id") is { } error) return error;
        if (ctx.Values["chargeId"] is not string chargeId) return null;
        await using var cmd = new MySqlCommand("SELECT contract_id FROM charges WHERE id = @c", ctx.Conn, ctx.Tx);
        cmd.Parameters.AddWithValue("@c", chargeId);
        return await cmd.ExecuteScalarAsync() as string == (string)ctx.Values["contractId"]!
            ? null
            : "El cargo del pago no pertenece al mismo contrato";
    }

    static async Task<string?> LedgerRule(WriteContext ctx, string table, string voidsJson, string voidsCol)
    {
        if (ctx.IsDelete) return "Los registros contables no se eliminan; anúlalos";
        if (ctx.Values[voidsJson] is not string target) return null;
        if (!ctx.IsAdmin) return "Solo un administrador puede anular";
        await using var cmd = new MySqlCommand(
            $"SELECT contract_id, amount_cents, {voidsCol} FROM {table} WHERE id = @t FOR UPDATE", ctx.Conn, ctx.Tx);
        cmd.Parameters.AddWithValue("@t", target);
        await using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) return "El registro a anular no existe";
        if (r.GetString(0) != (string)ctx.Values["contractId"]! || r.GetInt64(1) != (long)ctx.Values["amountCents"]!)
            return "La anulación debe ser del mismo contrato y monto";
        if (!r.IsDBNull(2)) return "No se puede anular una anulación";
        return null; // UNIQUE(voids_*_id) prevents voiding twice
    }

    static async Task<string?> MeterRule(WriteContext ctx)
    {
        if (ctx.IsDelete) return null;
        var v = ctx.Values;
        var cmd = new MySqlCommand(
            "SELECT MAX(value_milli) FROM meter_readings WHERE room_id = @r AND meter = @m AND id <> @id " +
            "AND deleted_at IS NULL AND read_at < @at", ctx.Conn, ctx.Tx);
        cmd.Parameters.AddWithValue("@r", v["roomId"]);
        cmd.Parameters.AddWithValue("@m", v["meter"]);
        cmd.Parameters.AddWithValue("@id", ctx.Id);
        cmd.Parameters.AddWithValue("@at", v["readAt"]);
        await using (cmd)
            return await cmd.ExecuteScalarAsync() is long prev && (long)v["valueMilli"]! < prev
                ? "La lectura no puede ser menor que la anterior"
                : null;
    }

    static bool ChangedExcept(WriteContext ctx, EntityDef e, params string[] allowed) =>
        ChangedExcept(e, ctx.Existing!, ctx.Values, allowed);

    /// <summary>True if any column other than <paramref name="allowed"/> differs between the stored row and the payload.</summary>
    public static bool ChangedExcept(EntityDef e, Dictionary<string, object?> existing, Dictionary<string, object?> values,
        IEnumerable<string> allowed) =>
        e.Cols.Any(c => !allowed.Contains(c.Json) && !Equals(existing[c.Json], Normalize(c, values[c.Json])));

    static async Task<long> CountAsync(WriteContext ctx, string sql, params (string, object?)[] ps)
    {
        await using var cmd = new MySqlCommand(sql, ctx.Conn, ctx.Tx);
        foreach (var (k, val) in ps) cmd.Parameters.AddWithValue(k, val);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    // ---------------- JSON <-> DB ----------------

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

    /// <summary>Parsed payload value -> same shape as <see cref="ToJson"/> (for comparisons).</summary>
    public static object? Normalize(Col c, object? v) => v is DateTime d ? ToJson(c, d) : v;
}
