using System.Text.Json;
using HouseVegas.Api;

namespace HouseVegas.Api.Tests;

public class EntitiesTests
{
    public static JsonElement Room(string id, string code = "301", long floor = 3, (string Key, object? Value)? extra = null)
    {
        var d = new Dictionary<string, object?>
        {
            ["id"] = id, ["version"] = 0, ["createdAt"] = 1765000000000, ["updatedAt"] = 1765000000000,
            ["deletedAt"] = null, ["syncStatus"] = "pending", ["floor"] = floor, ["code"] = code, ["type"] = "",
            ["monthlyRateCents"] = 50000, ["nightlyRateCents"] = null, ["hourlyRateCents"] = null,
            ["blockStatus"] = null, ["notes"] = "",
        };
        if (extra is var (k, v)) d[k] = v;
        return JsonSerializer.SerializeToElement(d);
    }

    static string? Validate(JsonElement p) => Entities.ValidateRoom(Entities.ReadPayload(Entities.Rooms, p));

    [Fact]
    public void Room_rules_mirror_app()
    {
        var id = Guid.NewGuid().ToString();
        Assert.Null(Validate(Room(id)));
        Assert.NotNull(Validate(Room(id, floor: 0)));
        Assert.NotNull(Validate(Room(id, floor: 7)));
        Assert.NotNull(Validate(Room(id, code: " ")));
        Assert.NotNull(Validate(Room(id, extra: ("monthlyRateCents", -1))));
        Assert.NotNull(Validate(Room(id, extra: ("blockStatus", "occupied"))));
        Assert.Null(Validate(Room(id, extra: ("blockStatus", "outOfService"))));
    }

    [Fact]
    public void Schema_is_embedded_and_covers_every_sync_entity()
    {
        using var s = typeof(Db).Assembly.GetManifestResourceStream("schema.sql");
        Assert.NotNull(s);
        var sql = new StreamReader(s).ReadToEnd();
        foreach (var e in Entities.ByName.Values)
        {
            Assert.Contains($"CREATE TABLE IF NOT EXISTS {e.Table} (", sql);
            foreach (var c in e.Cols) Assert.Matches($@"\n\s+{c.Name}\s", sql);
        }
    }

    [Fact]
    public void Passwords_hash_and_verify()
    {
        var h = Passwords.Hash("Vegas2026!");
        Assert.StartsWith("pbkdf2$", h);
        Assert.NotEqual(h, Passwords.Hash("Vegas2026!")); // salted
        Assert.True(Passwords.Verify("Vegas2026!", h));
        Assert.False(Passwords.Verify("vegas2026!", h));
        Assert.False(Passwords.Verify("x", "garbage"));
    }

    [Fact]
    public void Payload_is_type_checked()
    {
        var id = Guid.NewGuid().ToString();
        Assert.Throws<BadPayloadException>(() => Validate(Room(id, extra: ("floor", "3"))));
        Assert.Throws<BadPayloadException>(() => Validate(Room(id, extra: ("code", null))));
        var t = Entities.ReadPayload(Entities.Rooms, Room(id))["createdAt"];
        Assert.Equal(1765000000000, Entities.ToJson(Entities.Rooms.Cols[1], t!));
    }
}
