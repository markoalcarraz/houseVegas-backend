using System.Net;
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
    const string Key = "test-key";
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
            b.UseSetting("ApiKey", Key);
        });
        _http = _factory.CreateClient();
        _http.DefaultRequestHeaders.Add("X-Api-Key", Key);
    }

    public void Dispose() { _http?.Dispose(); _factory?.Dispose(); }

    static Mutation M(string id, long baseVersion, JsonElement payload, string? key = null, string op = "upsert") =>
        new(key ?? Guid.NewGuid().ToString(), "rooms", id, op, baseVersion, payload);

    async Task<List<MutationResult>> Push(string device, params Mutation[] ms)
    {
        var res = await _http!.PostAsJsonAsync("/api/sync/push", new PushRequest(device, [.. ms]));
        res.EnsureSuccessStatusCode();
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("results").Deserialize<List<MutationResult>>(JsonSerializerOptions.Web)!;
    }

    async Task<PullResponse> Pull(long since, int limit = 500) =>
        (await _http!.GetFromJsonAsync<PullResponse>($"/api/sync/pull?since={since}&limit={limit}"))!;

    [MySqlFact]
    public async Task Requires_api_key()
    {
        using var anon = _factory!.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/sync/pull")).StatusCode);
    }

    [MySqlFact]
    public async Task Push_is_idempotent_and_pull_returns_changes_in_order()
    {
        var a = Guid.NewGuid().ToString();
        var b = Guid.NewGuid().ToString();
        var key = Guid.NewGuid().ToString();

        var r = await Push("dev1", M(a, 0, Room(a, "101", 1), key), M(b, 0, Room(b, "102", 1)));
        Assert.All(r, x => Assert.Equal("applied", x.Status));

        // Retry of the same mutation (lost response) -> no duplicate write.
        var retry = await Push("dev1", M(a, 0, Room(a, "101", 1), key));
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
        var id = Guid.NewGuid().ToString();
        // Created and edited offline: both queued with baseVersion 0.
        var r = await Push("dev1", M(id, 0, Room(id, "201", 2)), M(id, 0, Room(id, "201", 2, ("notes", "editada"))));
        Assert.All(r, x => Assert.Equal("applied", x.Status));

        var stale = await Push("dev2", M(id, r[0].Version!.Value, Room(id, "201", 2, ("notes", "otro"))));
        Assert.Equal("conflict", stale[0].Status);
        Assert.Equal("editada", stale[0].ServerRow!["notes"]!.ToString());

        var fresh = await Push("dev2", M(id, r[1].Version!.Value, Room(id, "201", 2, ("notes", "otro"))));
        Assert.Equal("applied", fresh[0].Status);
    }

    [MySqlFact]
    public async Task Rejects_invalid_rooms_and_duplicate_codes_but_allows_reuse_after_delete()
    {
        var a = Guid.NewGuid().ToString();
        var b = Guid.NewGuid().ToString();
        var c = Guid.NewGuid().ToString();
        Assert.Equal("rejected", (await Push("dev1", M(a, 0, Room(a, floor: 9))))[0].Status);

        Assert.Equal("applied", (await Push("dev1", M(a, 0, Room(a, "301"))))[0].Status);
        var dup = await Push("dev1", M(b, 0, Room(b, "301")));
        Assert.Equal("rejected", dup[0].Status);
        Assert.Contains("301", dup[0].Error);

        var del = await Push("dev1", M(a, 0, Room(a, "301", extra: ("deletedAt", 1765000001000)), op: "delete"));
        Assert.Equal("applied", del[0].Status);
        Assert.Equal("applied", (await Push("dev1", M(c, 0, Room(c, "301"))))[0].Status);

        var deleted = (await Pull(0)).Changes.Single(x => x.Data["id"]!.ToString() == a);
        Assert.NotNull(deleted.Data["deletedAt"]);
    }
}
