using System.Security.Claims;
using System.Text.Json;
using MySqlConnector;

namespace HouseVegas.Api;

public record Mutation(string IdempotencyKey, string Entity, string EntityId, string Op, long BaseVersion, JsonElement Payload);
public record PushRequest(string DeviceId, List<Mutation> Mutations);
public record MutationResult(string IdempotencyKey, string Status, long? Version = null, string? Error = null,
    Dictionary<string, object?>? ServerRow = null);
public record Change(string Entity, Dictionary<string, object?> Data);
public record PullResponse(List<Change> Changes, long Cursor, bool HasMore);

public static class Sync
{
    public const int MaxBatch = 500;

    // MySQL errors caused by the data itself -> "rejected" (anything else is a 500).
    static readonly HashSet<MySqlErrorCode> DataErrors =
    [
        MySqlErrorCode.DuplicateKeyEntry, MySqlErrorCode.DataTooLong, (MySqlErrorCode)3819 /* check constraint violated */,
        MySqlErrorCode.NoReferencedRow2, MySqlErrorCode.TruncatedWrongValueForField,
    ];

    public static void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/sync").RequireAuthorization();

        g.MapPost("/push", async (PushRequest req, ClaimsPrincipal user, MySqlDataSource ds) =>
        {
            if (string.IsNullOrWhiteSpace(req.DeviceId) || req.DeviceId.Length > 64)
                return Results.BadRequest("deviceId inválido");
            if (req.Mutations is null || req.Mutations.Count > MaxBatch)
                return Results.BadRequest($"Entre 0 y {MaxBatch} mutaciones por lote");
            var results = new List<MutationResult>();
            // In order: the client's queue order is causal.
            var isAdmin = user.IsInRole(Auth.Admin);
            foreach (var m in req.Mutations) results.Add(await ApplyAsync(ds, req.DeviceId, m, isAdmin));
            return Results.Ok(new { results });
        });

        g.MapGet("/pull", async (MySqlDataSource ds, long since = 0, int limit = 500) =>
        {
            if (since < 0 || limit is < 1 or > 1000) return Results.BadRequest("since/limit inválidos");
            return Results.Ok(await PullAsync(ds, since, limit));
        });
    }

    public static async Task<MutationResult> ApplyAsync(MySqlDataSource ds, string deviceId, Mutation m, bool isAdmin)
    {
        if (!Guid.TryParse(m.IdempotencyKey, out _) || !Guid.TryParse(m.EntityId, out _))
            return new(m.IdempotencyKey, "rejected", Error: "idempotencyKey/entityId deben ser UUID");
        if (!Entities.ByName.TryGetValue(m.Entity, out var e))
            return new(m.IdempotencyKey, "rejected", Error: $"Entidad no soportada: {m.Entity}");

        await using var conn = await ds.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        // 1. Already processed? Return the stored outcome; a retry never duplicates.
        var done = await ScalarAsync(conn, tx, "SELECT version FROM processed_mutations WHERE idempotency_key = @k",
            ("@k", m.IdempotencyKey));
        if (done is long doneVersion) return new(m.IdempotencyKey, "duplicate", doneVersion);

        // 2. Lock the row and check the version the client based its edit on.
        //    The same device's later edits build on its own earlier ones, so they never conflict with themselves.
        long? current = null;
        string? lastDevice = null;
        await using (var cmd = Cmd(conn, tx, $"SELECT version, last_device_id FROM {e.Table} WHERE id = @id FOR UPDATE",
                         ("@id", m.EntityId)))
        await using (var r = await cmd.ExecuteReaderAsync())
            if (await r.ReadAsync()) (current, lastDevice) = (r.GetInt64(0), r.GetString(1));

        if (current is long cur && cur != m.BaseVersion && lastDevice != deviceId)
            return new(m.IdempotencyKey, "conflict", cur, "Modificado en otro dispositivo",
                await ReadRowAsync(conn, tx, e, m.EntityId));

        var existing = current is null ? null : await ReadRowAsync(conn, tx, e, m.EntityId);

        // 3. Validate (trust boundary).
        Dictionary<string, object?> values;
        try
        {
            values = Entities.ReadPayload(e, m.Payload);
            if ((string)values["id"]! != m.EntityId) throw new BadPayloadException("id no coincide con entityId");
        }
        catch (BadPayloadException ex) { return new(m.IdempotencyKey, "rejected", Error: ex.Message); }
        if (existing is not null && e.AppendOnly &&
            Entities.ChangedExcept(e, existing, values, [.. e.Mutable ?? [], "updatedAt"]))
            return new(m.IdempotencyKey, "rejected", Error: "Los registros contables no se modifican; anúlalos");
        try
        {
            var ctx = new WriteContext(conn, tx, m.EntityId, values, existing, isAdmin, m.Op == "delete");
            if (e.Rule is not null && await e.Rule(ctx) is { } error) return new(m.IdempotencyKey, "rejected", Error: error);
        }
        catch (MySqlException ex) when (DataErrors.Contains(ex.ErrorCode))
        {
            return new(m.IdempotencyKey, "rejected", Error: ex.Message);
        }

        // 4. Write with a new global version. The counter row lock serializes writers until commit,
        //    so versions become visible in order and pull cursors never skip a change.
        try
        {
            await Cmd(conn, tx, "UPDATE sync_counter SET value = LAST_INSERT_ID(value + 1) WHERE id = 1").ExecuteNonQueryAsync();
            var version = Convert.ToInt64(await ScalarAsync(conn, tx, "SELECT LAST_INSERT_ID()"));

            var cols = e.Cols.Select(c => c.Name).Concat(["version", "last_device_id"]).ToList();
            var sql = $"INSERT INTO {e.Table} ({string.Join(", ", cols)}) VALUES ({string.Join(", ", cols.Select(c => "@" + c))}) AS n " +
                      $"ON DUPLICATE KEY UPDATE {string.Join(", ", cols.Where(c => c != "id" && c != "created_at").Select(c => $"{c} = n.{c}"))}";
            await using var up = Cmd(conn, tx, sql, ("@version", version), ("@last_device_id", deviceId));
            foreach (var c in e.Cols) up.Parameters.AddWithValue("@" + c.Name, values[c.Json]);
            await up.ExecuteNonQueryAsync();

            await Cmd(conn, tx,
                "INSERT INTO processed_mutations (idempotency_key, entity, entity_id, version, device_id) VALUES (@k, @e, @id, @v, @d)",
                ("@k", m.IdempotencyKey), ("@e", e.Name), ("@id", m.EntityId), ("@v", version), ("@d", deviceId)).ExecuteNonQueryAsync();

            await tx.CommitAsync();
            return new(m.IdempotencyKey, "applied", version);
        }
        catch (MySqlException ex) when (DataErrors.Contains(ex.ErrorCode))
        {
            await tx.RollbackAsync();
            var msg = (ex.ErrorCode, e.Name) switch
            {
                (MySqlErrorCode.DuplicateKeyEntry, "rooms") => $"Ya existe la habitación {values["code"]}",
                (MySqlErrorCode.DuplicateKeyEntry, "occupants") => "Ya existe un ocupante con ese documento",
                (MySqlErrorCode.DuplicateKeyEntry, "charges" or "payments") => "Ese registro ya fue anulado",
                (MySqlErrorCode.NoReferencedRow2, _) => "Falta un registro relacionado (habitación, ocupante o contrato)",
                ((MySqlErrorCode)3819, _) => "Valor fuera de los permitidos",
                _ => ex.Message,
            };
            return new(m.IdempotencyKey, "rejected", Error: msg);
        }
    }

    public static async Task<PullResponse> PullAsync(MySqlDataSource ds, long since, int limit)
    {
        await using var conn = await ds.OpenConnectionAsync();
        var changes = new List<(long Version, Change Change)>();
        foreach (var e in Entities.ByName.Values)
        {
            await using var cmd = Cmd(conn, null,
                $"SELECT version, {string.Join(", ", e.Cols.Select(c => c.Name))} FROM {e.Table} " +
                "WHERE version > @since ORDER BY version LIMIT @lim", ("@since", since), ("@lim", limit + 1));
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) changes.Add((r.GetInt64(0), new(e.Name, ToData(e, r))));
        }
        // Per-table top-(limit+1) merged by version == global top-(limit+1).
        var page = changes.OrderBy(c => c.Version).Take(limit).ToList();
        return new(page.Select(c => c.Change).ToList(), page.Count > 0 ? page[^1].Version : since, changes.Count > limit);
    }

    static async Task<Dictionary<string, object?>?> ReadRowAsync(MySqlConnection conn, MySqlTransaction tx, EntityDef e, string id)
    {
        await using var cmd = Cmd(conn, tx, $"SELECT version, {string.Join(", ", e.Cols.Select(c => c.Name))} FROM {e.Table} WHERE id = @id",
            ("@id", id));
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? ToData(e, r) : null;
    }

    static Dictionary<string, object?> ToData(EntityDef e, MySqlDataReader r)
    {
        var d = new Dictionary<string, object?> { ["version"] = r.GetInt64(0) };
        for (var i = 0; i < e.Cols.Length; i++) d[e.Cols[i].Json] = Entities.ToJson(e.Cols[i], r.GetValue(i + 1));
        return d;
    }

    static MySqlCommand Cmd(MySqlConnection conn, MySqlTransaction? tx, string sql, params (string, object?)[] ps)
    {
        var cmd = new MySqlCommand(sql, conn, tx);
        foreach (var (k, v) in ps) cmd.Parameters.AddWithValue(k, v);
        return cmd;
    }

    static async Task<object?> ScalarAsync(MySqlConnection conn, MySqlTransaction tx, string sql, params (string, object?)[] ps)
    {
        await using var cmd = Cmd(conn, tx, sql, ps);
        return await cmd.ExecuteScalarAsync();
    }
}
