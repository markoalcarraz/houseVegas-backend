using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using HouseVegas.Api;
using Microsoft.AspNetCore.Mvc.Testing;
using MySqlConnector;
using static HouseVegas.Api.Tests.EntitiesTests;

namespace HouseVegas.Api.Tests;

/// <summary>Skipped unless HOUSEVEGAS_TEST_DB holds a MySQL connection string (its database is dropped!).</summary>
public sealed class MySqlFactAttribute : FactAttribute
{
    public static readonly string? Conn = Environment.GetEnvironmentVariable("HOUSEVEGAS_TEST_DB");
    public MySqlFactAttribute() { if (Conn is null) Skip = "Define HOUSEVEGAS_TEST_DB para pruebas con MySQL"; }
}

public class SyncTests : IDisposable
{
    const string AdminPassword = "admin-pass-123";
    readonly WebApplicationFactory<Program>? _factory;
    readonly HttpClient? _http;

    public SyncTests()
    {
        if (MySqlFactAttribute.Conn is null) return;
        var csb = new MySqlConnectionStringBuilder(MySqlFactAttribute.Conn);
        var db = csb.Database;
        csb.Database = "";
        using (var c = new MySqlConnection(csb.ConnectionString))
        {
            c.Open();
            new MySqlCommand($"DROP DATABASE IF EXISTS `{db}`", c).ExecuteNonQuery();
        }
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:Default", MySqlFactAttribute.Conn);
            b.UseSetting("Jwt:Key", "test-key-test-key-test-key-test-key-0123");
            b.UseSetting("Admin:Username", "admin");
            b.UseSetting("Admin:Password", AdminPassword);
        });
        _http = Login("admin", AdminPassword).Result;
    }

    public void Dispose() { _http?.Dispose(); _factory?.Dispose(); }

    async Task<HttpClient> Login(string user, string password)
    {
        var http = _factory!.CreateClient();
        var res = await http.PostAsJsonAsync("/api/auth/login", new LoginRequest(user, password));
        res.EnsureSuccessStatusCode();
        var login = (await res.Content.ReadFromJsonAsync<LoginResponse>())!;
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
        return http;
    }

    static Mutation M(string entity, string id, long baseVersion, JsonElement payload, string? key = null, string op = "upsert") =>
        new(key ?? Guid.NewGuid().ToString(), entity, id, op, baseVersion, payload);

    static Mutation R(string id, long baseVersion, JsonElement payload, string? key = null, string op = "upsert") =>
        M("rooms", id, baseVersion, payload, key, op);

    static string Id() => Guid.NewGuid().ToString();

    static long Ms(DateTime d) => new DateTimeOffset(d, TimeSpan.Zero).ToUnixTimeMilliseconds();

    static JsonElement Json(Dictionary<string, object?> d)
    {
        d["createdAt"] = d["updatedAt"] = 1765000000000;
        d.TryAdd("deletedAt", null);
        return JsonSerializer.SerializeToElement(d);
    }

    static JsonElement Occupant(string id, string doc) => Json(new()
    {
        ["id"] = id, ["fullName"] = "Ana Pérez", ["docType"] = "DNI", ["docNumber"] = doc, ["phone"] = "", ["email"] = "",
    });

    static JsonElement Contract(string id, string room, string occ, DateTime start, DateTime? end, string status = "reserved",
        string cycle = "nightly") => Json(new()
    {
        ["id"] = id, ["roomId"] = room, ["occupantId"] = occ, ["status"] = status, ["billingCycle"] = cycle,
        ["startAt"] = Ms(start), ["endAt"] = end is null ? null : Ms(end.Value), ["rateCents"] = 6000L, ["depositCents"] = 0L,
        ["checkedInAt"] = null, ["checkedOutAt"] = null,
    });

    static JsonElement Payment(string id, string contract, long amount, string? voids = null, string? charge = null) => Json(new()
    {
        ["id"] = id, ["contractId"] = contract, ["amountCents"] = amount, ["method"] = "cash", ["paidAt"] = 1765000000000,
        ["reference"] = "", ["voidsPaymentId"] = voids, ["chargeId"] = charge,
    });

    static JsonElement Charge(string id, string contract, long amount, long? due) => Json(new()
    {
        ["id"] = id, ["contractId"] = contract, ["type"] = "rent", ["period"] = "2027-02", ["amountCents"] = amount,
        ["dueDate"] = due, ["description"] = "Alquiler", ["voidsChargeId"] = null,
    });

    async Task<List<MutationResult>> Push(HttpClient http, string device, params Mutation[] ms)
    {
        var res = await http.PostAsJsonAsync("/api/sync/push", new PushRequest(device, [.. ms]));
        res.EnsureSuccessStatusCode();
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("results").Deserialize<List<MutationResult>>(JsonSerializerOptions.Web)!;
    }

    Task<List<MutationResult>> Push(string device, params Mutation[] ms) => Push(_http!, device, ms);

    async Task<PullResponse> Pull(long since, int limit = 500) =>
        (await _http!.GetFromJsonAsync<PullResponse>($"/api/sync/pull?since={since}&limit={limit}"))!;

    [MySqlFact]
    public async Task Requires_valid_login()
    {
        using var anon = _factory!.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/sync/pull")).StatusCode);
        var bad = await anon.PostAsJsonAsync("/api/auth/login", new LoginRequest("admin", "wrong-password"));
        Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);
    }

    [MySqlFact]
    public async Task Push_is_idempotent_and_pull_returns_changes_in_order()
    {
        var a = Id();
        var b = Id();
        var key = Id();

        var r = await Push("dev1", R(a, 0, Room(a, "101", 1), key), R(b, 0, Room(b, "102", 1)));
        Assert.All(r, x => Assert.Equal("applied", x.Status));

        var retry = await Push("dev1", R(a, 0, Room(a, "101", 1), key));
        Assert.Equal(("duplicate", r[0].Version), (retry[0].Status, retry[0].Version));

        var page1 = await Pull(0, limit: 1);
        Assert.True(page1.HasMore);
        Assert.Equal(a, page1.Changes.Single().Data["id"]!.ToString());
        var page2 = await Pull(page1.Cursor);
        Assert.False(page2.HasMore);
        Assert.Equal(b, page2.Changes.Single().Data["id"]!.ToString());
        Assert.Empty((await Pull(page2.Cursor)).Changes);
    }

    [MySqlFact]
    public async Task Same_device_sequential_edits_do_not_conflict_but_other_device_does()
    {
        var id = Id();
        var r = await Push("dev1", R(id, 0, Room(id, "201", 2)), R(id, 0, Room(id, "201", 2, extra: ("notes", "editada"))));
        Assert.All(r, x => Assert.Equal("applied", x.Status));

        var stale = await Push("dev2", R(id, r[0].Version!.Value, Room(id, "201", 2, extra: ("notes", "otro"))));
        Assert.Equal("conflict", stale[0].Status);
        Assert.Equal("editada", stale[0].ServerRow!["notes"]!.ToString());

        var fresh = await Push("dev2", R(id, r[1].Version!.Value, Room(id, "201", 2, extra: ("notes", "otro"))));
        Assert.Equal("applied", fresh[0].Status);
    }

    [MySqlFact]
    public async Task Rejects_invalid_rooms_and_duplicate_codes_but_allows_reuse_after_delete()
    {
        var a = Id();
        var b = Id();
        var c = Id();
        Assert.Equal("rejected", (await Push("dev1", R(a, 0, Room(a, floor: 9))))[0].Status);

        Assert.Equal("applied", (await Push("dev1", R(a, 0, Room(a, "301"))))[0].Status);
        var dup = await Push("dev1", R(b, 0, Room(b, "301")));
        Assert.Equal("rejected", dup[0].Status);
        Assert.Contains("301", dup[0].Error);

        var del = await Push("dev1", R(a, 0, Room(a, "301", extra: ("deletedAt", 1765000001000)), op: "delete"));
        Assert.Equal("applied", del[0].Status);
        Assert.Equal("applied", (await Push("dev1", R(c, 0, Room(c, "301"))))[0].Status);

        var deleted = (await Pull(0)).Changes.Single(x => x.Data["id"]!.ToString() == a);
        Assert.NotNull(deleted.Data["deletedAt"]);
    }

    [MySqlFact]
    public async Task Contracts_cannot_overlap_in_the_same_room()
    {
        var (room, occ) = (Id(), Id());
        var d = new DateTime(2027, 1, 10, 14, 0, 0, DateTimeKind.Utc);
        await Push("dev1", R(room, 0, Room(room, "401", 4)), M("occupants", occ, 0, Occupant(occ, "12345678")));

        var c1 = Id();
        Assert.Equal("applied", (await Push("dev1", M("contracts", c1, 0, Contract(c1, room, occ, d, d.AddDays(3)))))[0].Status);

        var c2 = Id();
        var clash = await Push("dev1", M("contracts", c2, 0, Contract(c2, room, occ, d.AddDays(2), d.AddDays(5))));
        Assert.Equal("rejected", clash[0].Status);

        // Back-to-back is fine: [start, end) intervals.
        Assert.Equal("applied", (await Push("dev1", M("contracts", c2, 0, Contract(c2, room, occ, d.AddDays(3), d.AddDays(5)))))[0].Status);

        // Open-ended monthly lease blocks everything after it.
        var c3 = Id();
        Assert.Equal("rejected", (await Push("dev1",
            M("contracts", c3, 0, Contract(c3, room, occ, d.AddDays(-30), null, cycle: "monthly"))))[0].Status);
    }

    [MySqlFact]
    public async Task Ledger_is_append_only_and_voids_need_admin()
    {
        var (room, occ, contract) = (Id(), Id(), Id());
        var d = new DateTime(2027, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        await Push("dev1", R(room, 0, Room(room, "501", 5)), M("occupants", occ, 0, Occupant(occ, "87654321")),
            M("contracts", contract, 0, Contract(contract, room, occ, d, null, "active", "monthly")));

        var p = Id();
        Assert.Equal("applied", (await Push("dev1", M("payments", p, 0, Payment(p, contract, 50000))))[0].Status);
        var edit = await Push("dev1", M("payments", p, 0, Payment(p, contract, 1)));
        Assert.Equal("rejected", edit[0].Status);

        // Operator cannot void; admin can, once, for the same amount.
        await _http!.PostAsJsonAsync("/api/users", new CreateUserRequest("oper", "oper-pass-123", Auth.Operator));
        using var oper = await Login("oper", "oper-pass-123");
        var v = Id();
        Assert.Equal("rejected", (await Push(oper, "dev1", M("payments", v, 0, Payment(v, contract, 50000, voids: p))))[0].Status);
        Assert.Equal("rejected", (await Push("dev1", M("payments", v, 0, Payment(v, contract, 100, voids: p))))[0].Status);
        Assert.Equal("applied", (await Push("dev1", M("payments", v, 0, Payment(v, contract, 50000, voids: p))))[0].Status);
        var v2 = Id();
        Assert.Equal("rejected", (await Push("dev1", M("payments", v2, 0, Payment(v2, contract, 50000, voids: p))))[0].Status);

        // Charges: only the due date may change (prórroga); payments may target a charge of the same contract.
        var ch = Id();
        var created = await Push("dev1", M("charges", ch, 0, Charge(ch, contract, 50000, 1765000000000)));
        Assert.Equal("applied", created[0].Status);
        Assert.Equal("applied", (await Push("dev1", M("charges", ch, 0, Charge(ch, contract, 50000, 1766000000000))))[0].Status);
        Assert.Equal("rejected", (await Push("dev1", M("charges", ch, 0, Charge(ch, contract, 1, 1766000000000))))[0].Status);
        var p2 = Id();
        Assert.Equal("applied", (await Push("dev1", M("payments", p2, 0, Payment(p2, contract, 20000, charge: ch))))[0].Status);
        var (room2, contract2, p3) = (Id(), Id(), Id());
        await Push("dev1", R(room2, 0, Room(room2, "503", 5)),
            M("contracts", contract2, 0, Contract(contract2, room2, occ, d, null, "active", "monthly")));
        Assert.Equal("rejected", (await Push("dev1", M("payments", p3, 0, Payment(p3, contract2, 100, charge: ch))))[0].Status);

        // Operator may change a room's block but not create rooms.
        var r2 = Id();
        Assert.Equal("rejected", (await Push(oper, "dev2", R(r2, 0, Room(r2, "502", 5))))[0].Status);
        var roomRow = (await Pull(0)).Changes.Single(x => x.Data["id"]!.ToString() == room).Data;
        var block = await Push(oper, "dev2", R(room, Convert.ToInt64(roomRow["version"]!.ToString()),
            Room(room, "501", 5, extra: ("blockStatus", "cleaningOrTurnover"))));
        Assert.Equal("applied", block[0].Status);
    }
}
