using MySqlConnector;

namespace HouseVegas.Api;

public static class Db
{
    // Idempotent DDL, run at startup. Add tables here as each milestone lands.
    // All times are UTC. `version` comes from sync_counter (global, monotonic) and is the pull cursor.
    const string Schema = """
        CREATE TABLE IF NOT EXISTS sync_counter (
          id TINYINT PRIMARY KEY,
          value BIGINT NOT NULL
        );
        INSERT IGNORE INTO sync_counter (id, value) VALUES (1, 0);

        CREATE TABLE IF NOT EXISTS processed_mutations (
          idempotency_key CHAR(36) PRIMARY KEY,
          entity VARCHAR(40) NOT NULL,
          entity_id CHAR(36) NOT NULL,
          version BIGINT NOT NULL,
          device_id VARCHAR(64) NOT NULL,
          processed_at DATETIME(3) NOT NULL DEFAULT (UTC_TIMESTAMP(3))
        );

        CREATE TABLE IF NOT EXISTS rooms (
          id CHAR(36) PRIMARY KEY,
          version BIGINT NOT NULL,
          last_device_id VARCHAR(64) NOT NULL,
          created_at DATETIME(3) NOT NULL,
          updated_at DATETIME(3) NOT NULL,
          deleted_at DATETIME(3) NULL,
          floor SMALLINT NOT NULL CHECK (floor BETWEEN 1 AND 6),
          code VARCHAR(20) NOT NULL,
          type VARCHAR(50) NOT NULL DEFAULT '',
          monthly_rate_cents BIGINT NULL CHECK (monthly_rate_cents >= 0),
          nightly_rate_cents BIGINT NULL CHECK (nightly_rate_cents >= 0),
          hourly_rate_cents BIGINT NULL CHECK (hourly_rate_cents >= 0),
          block_status VARCHAR(30) NULL,
          notes TEXT NOT NULL,
          -- unique code among non-deleted rooms (MySQL has no partial indexes)
          active_code VARCHAR(20) AS (IF(deleted_at IS NULL, code, NULL)) STORED UNIQUE,
          INDEX ix_rooms_version (version)
        );
        """;

    public static async Task EnsureSchemaAsync(string connectionString)
    {
        var csb = new MySqlConnectionStringBuilder(connectionString);
        var database = csb.Database;
        csb.Database = "";
        await using (var conn = new MySqlConnection(csb.ConnectionString))
        {
            await conn.OpenAsync();
            await new MySqlCommand($"CREATE DATABASE IF NOT EXISTS `{database}` CHARACTER SET utf8mb4", conn)
                .ExecuteNonQueryAsync();
        }
        await using var db = new MySqlConnection(connectionString);
        await db.OpenAsync();
        await new MySqlCommand(Schema, db).ExecuteNonQueryAsync();
    }
}
