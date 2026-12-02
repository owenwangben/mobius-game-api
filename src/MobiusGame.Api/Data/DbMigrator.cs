using System.Reflection;
using Npgsql;

namespace MobiusGame.Api.Data;

/// <summary>
/// 依檔名順序執行 Data/Migrations/*.sql（內嵌資源），已執行過的記在 schema_migrations。
/// 用 PostgreSQL advisory lock 確保多個 API 執行個體同時啟動時，只有一個在跑 migration。
/// </summary>
public sealed class DbMigrator(NpgsqlDataSource dataSource, ILogger<DbMigrator> logger)
{
    private const long LockKey = 0x4D6F62697573; // "Mobius"
    private const string ResourcePrefix = "MobiusGame.Api.Data.Migrations.";

    public async Task MigrateAsync(CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);

        await Exec(conn, null, "SELECT pg_advisory_lock(@k)", ct, ("k", LockKey));
        try
        {
            await Exec(conn, null, """
                CREATE TABLE IF NOT EXISTS schema_migrations (
                    version    text        PRIMARY KEY,
                    applied_at timestamptz NOT NULL DEFAULT now()
                )
                """, ct);

            var applied = new HashSet<string>();
            await using (var cmd = new NpgsqlCommand("SELECT version FROM schema_migrations", conn))
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    applied.Add(reader.GetString(0));
                }
            }

            var assembly = Assembly.GetExecutingAssembly();
            var scripts = assembly.GetManifestResourceNames()
                .Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal) && n.EndsWith(".sql", StringComparison.Ordinal))
                .OrderBy(n => n, StringComparer.Ordinal);

            foreach (var resource in scripts)
            {
                var version = resource[ResourcePrefix.Length..^".sql".Length];
                if (applied.Contains(version))
                {
                    continue;
                }

                await using var stream = assembly.GetManifestResourceStream(resource)!;
                using var sr = new StreamReader(stream);
                var sql = await sr.ReadToEndAsync(ct);

                // 每個 migration 一個交易：失敗就整個退回，不會留下一半的結構
                await using var tx = await conn.BeginTransactionAsync(ct);
                await Exec(conn, tx, sql, ct);
                await Exec(conn, tx, "INSERT INTO schema_migrations (version) VALUES (@v)", ct, ("v", version));
                await tx.CommitAsync(ct);
                logger.LogInformation("Applied migration {Version}", version);
            }
        }
        finally
        {
            await Exec(conn, null, "SELECT pg_advisory_unlock(@k)", CancellationToken.None, ("k", LockKey));
        }
    }

    private static async Task Exec(
        NpgsqlConnection conn, NpgsqlTransaction? tx, string sql, CancellationToken ct, params (string Name, object Value)[] args)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        await cmd.ExecuteNonQueryAsync(ct);
    }
}
