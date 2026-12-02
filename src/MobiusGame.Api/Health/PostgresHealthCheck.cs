using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;

namespace MobiusGame.Api.Health;

/// <summary>
/// 對資料庫執行 SELECT 1，確認連得上。
/// </summary>
public sealed class PostgresHealthCheck(NpgsqlDataSource dataSource) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var cmd = dataSource.CreateCommand("SELECT 1");
            await cmd.ExecuteScalarAsync(cancellationToken);
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("無法連線到 PostgreSQL", ex);
        }
    }
}
