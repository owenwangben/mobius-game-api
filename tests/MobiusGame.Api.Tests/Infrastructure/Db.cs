using Npgsql;

namespace MobiusGame.Api.Tests.Infrastructure;

/// <summary>直接查資料庫，驗證帳是平的。</summary>
public static class Db
{
    public static async Task<(int Used, int Reserved)> DeviceQuotaAsync(this PostgresFixture db, string deviceId, DateOnly date)
    {
        await using var cmd = db.DataSource.CreateCommand(
            "SELECT used, reserved FROM device_quota_daily WHERE device_id = @d AND quota_date = @t");
        cmd.Parameters.AddWithValue("d", deviceId);
        cmd.Parameters.AddWithValue("t", date);
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? (r.GetInt32(0), r.GetInt32(1)) : (0, 0);
    }

    public static async Task<(decimal Used, decimal Reserved)> BudgetAsync(this PostgresFixture db, DateOnly date)
    {
        await using var cmd = db.DataSource.CreateCommand(
            "SELECT used_usd, reserved_usd FROM budget_daily WHERE budget_date = @t");
        cmd.Parameters.AddWithValue("t", date);
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? (r.GetDecimal(0), r.GetDecimal(1)) : (0m, 0m);
    }

    public static async Task<T?> ScalarAsync<T>(this PostgresFixture db, string sql, params (string Name, object Value)[] args)
    {
        await using var cmd = db.DataSource.CreateCommand(sql);
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        var result = await cmd.ExecuteScalarAsync();
        return result is null or DBNull ? default : (T)result;
    }
}
