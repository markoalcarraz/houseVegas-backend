using MySqlConnector;

namespace HouseVegas.Api;

public static class Db
{
    /// <summary>
    /// Creates the database (if missing) and runs database/schema.sql (idempotent, embedded in the assembly).
    /// </summary>
    public static async Task EnsureSchemaAsync(string connectionString)
    {
        var csb = new MySqlConnectionStringBuilder(connectionString);
        var database = csb.Database;
        if (string.IsNullOrWhiteSpace(database)) throw new InvalidOperationException("La cadena de conexión no indica Database");
        csb.Database = "";
        await using (var conn = new MySqlConnection(csb.ConnectionString))
        {
            await conn.OpenAsync();
            await new MySqlCommand($"CREATE DATABASE IF NOT EXISTS `{database.Replace("`", "")}` CHARACTER SET utf8mb4", conn)
                .ExecuteNonQueryAsync();
        }

        await using var stream = typeof(Db).Assembly.GetManifestResourceStream("schema.sql")!;
        var schema = await new StreamReader(stream).ReadToEndAsync();
        await using var db = new MySqlConnection(connectionString);
        await db.OpenAsync();
        await new MySqlCommand(schema, db).ExecuteNonQueryAsync();
    }
}
