using Npgsql;

namespace Cairn.Server.Hosting;

internal static class ExternalPostgres
{
    internal static async Task ValidateAsync(ServerStorage storage, CancellationToken ct)
    {
        if (storage.Embedded) return;

        await using var connection = new NpgsqlConnection(storage.Connection);
        await connection.OpenAsync(ct);
        await using var version = new NpgsqlCommand("SELECT current_setting('server_version_num')::int", connection);
        if (await version.ExecuteScalarAsync(ct) is not int number || number is < 180000 or >= 190000)
            throw new InvalidOperationException("External PostgreSQL must be major version 18.");

        await using var capabilities = new NpgsqlCommand("""
            SELECT (TIMESTAMPTZ '2026-01-01 17:00:00+00' AT TIME ZONE 'Asia/Shanghai')::date = DATE '2026-01-02'
                AND EXISTS (SELECT FROM pg_available_extensions WHERE name = 'pg_trgm')
            """, connection);
        if (await capabilities.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("External PostgreSQL requires Asia/Shanghai timezone support and the pg_trgm extension files.");
    }
}
