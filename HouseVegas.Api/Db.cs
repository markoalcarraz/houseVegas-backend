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

        // Columns added after the first release (CREATE TABLE IF NOT EXISTS won't add them).
        foreach (var (table, column, ddl) in Migrations)
        {
            await using var check = new MySqlCommand(
                "SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @t AND COLUMN_NAME = @c", db);
            check.Parameters.AddWithValue("@t", table);
            check.Parameters.AddWithValue("@c", column);
            if (Convert.ToInt64(await check.ExecuteScalarAsync()) == 0)
                await new MySqlCommand(ddl, db).ExecuteNonQueryAsync();
        }
    }

    static readonly (string Table, string Column, string Ddl)[] Migrations =
    [
        ("contracts", "due_day", "ALTER TABLE contracts ADD COLUMN due_day TINYINT NULL CHECK (due_day BETWEEN 1 AND 31)"),
        ("payments", "charge_id",
            "ALTER TABLE payments ADD COLUMN charge_id CHAR(36) NULL, ADD CONSTRAINT fk_payments_charge FOREIGN KEY (charge_id) REFERENCES charges (id)"),
    ];
}
