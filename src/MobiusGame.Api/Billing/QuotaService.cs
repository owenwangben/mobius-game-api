using Microsoft.Extensions.Options;
using Npgsql;

namespace MobiusGame.Api.Billing;

/// <summary>
/// 額度的圈存 → 結算，做法比照銀行圈存：
/// 1. 圈存：呼叫 AI 前，先預扣裝置 1 次、全站預算「最大可能費用」。
/// 2. 結算：拿到實際 token 數後，把圈存轉成實際使用。
/// 3. 解圈：失敗時只退回圈存，不記使用。
///
/// 圈存用「帶條件的單句 UPDATE」完成：檢查與扣減在同一句 SQL，
/// 資料庫的列鎖保證兩個請求不會同時通過檢查，不需要先 SELECT 再 UPDATE。
/// </summary>
public sealed class QuotaService(
    NpgsqlDataSource db,
    IOptions<QuotaOptions> quota,
    IOptions<PricingOptions> pricing,
    TimeProvider clock)
{
    public PricingOptions Pricing => pricing.Value;

    public async Task<ReserveResult> ReserveAsync(string deviceId, decimal maxCostUsd, CancellationToken ct)
    {
        var date = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        maxCostUsd = RoundUp(maxCostUsd);

        await using var conn = await db.OpenConnectionAsync(ct);

        // 1. 裝置次數
        int? remaining;
        await using (var batch = new NpgsqlBatch(conn))
        {
            batch.BatchCommands.Add(Cmd(
                "INSERT INTO device_quota_daily (device_id, quota_date, call_limit) VALUES (@d, @t, @limit) ON CONFLICT DO NOTHING",
                ("d", deviceId), ("t", date), ("limit", quota.Value.DeviceDailyCalls)));
            batch.BatchCommands.Add(Cmd(
                """
                UPDATE device_quota_daily SET reserved = reserved + 1
                 WHERE device_id = @d AND quota_date = @t AND used + reserved + 1 <= call_limit
                RETURNING call_limit - used - reserved
                """,
                ("d", deviceId), ("t", date)));
            remaining = (int?)await batch.ExecuteScalarOrNullAsync(ct);
        }

        if (remaining is null)
        {
            return ReserveResult.DeviceQuotaExceeded;
        }

        // 2. 全站預算
        bool budgetOk;
        await using (var batch = new NpgsqlBatch(conn))
        {
            batch.BatchCommands.Add(Cmd(
                "INSERT INTO budget_daily (budget_date, limit_usd) VALUES (@t, @limit) ON CONFLICT DO NOTHING",
                ("t", date), ("limit", quota.Value.BudgetDailyUsd)));
            batch.BatchCommands.Add(Cmd(
                """
                UPDATE budget_daily SET reserved_usd = reserved_usd + @max
                 WHERE budget_date = @t AND used_usd + reserved_usd + @max <= limit_usd
                RETURNING 1
                """,
                ("t", date), ("max", maxCostUsd)));
            budgetOk = await batch.ExecuteScalarOrNullAsync(ct) is not null;
        }

        if (!budgetOk)
        {
            // 預算不足：把剛才圈存的裝置次數退回
            await using var undo = new NpgsqlCommand(
                "UPDATE device_quota_daily SET reserved = reserved - 1 WHERE device_id = @d AND quota_date = @t", conn);
            undo.Parameters.AddWithValue("d", deviceId);
            undo.Parameters.AddWithValue("t", date);
            await undo.ExecuteNonQueryAsync(CancellationToken.None);
            return ReserveResult.BudgetExceeded;
        }

        return ReserveResult.Ok(new Reservation(deviceId, date, maxCostUsd));
    }

    /// <summary>成功：裝置次數與費用都轉成實際使用。回傳裝置今天還剩幾次。</summary>
    public Task<int> SettleAsync(Reservation r, decimal actualCostUsd) =>
        FinishAsync(r, chargeDevice: true, actualCostUsd);

    /// <summary>AI 有回覆但不合規則：費用已經發生要記帳，但不扣裝置次數（玩家沒有拿到答案）。</summary>
    public Task<int> SettleCostOnlyAsync(Reservation r, decimal actualCostUsd) =>
        FinishAsync(r, chargeDevice: false, actualCostUsd);

    /// <summary>失敗：全部退回，不記使用。</summary>
    public Task<int> ReleaseAsync(Reservation r) =>
        FinishAsync(r, chargeDevice: false, actualCostUsd: 0m);

    private async Task<int> FinishAsync(Reservation r, bool chargeDevice, decimal actualCostUsd)
    {
        // 結算不受請求取消影響：已經圈存的一定要收尾，否則額度會一直卡在 reserved
        var ct = CancellationToken.None;
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        int remaining;
        await using (var cmd = new NpgsqlCommand(
            """
            UPDATE device_quota_daily SET reserved = reserved - 1, used = used + @charge
             WHERE device_id = @d AND quota_date = @t
            RETURNING call_limit - used - reserved
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("charge", chargeDevice ? 1 : 0);
            cmd.Parameters.AddWithValue("d", r.DeviceId);
            cmd.Parameters.AddWithValue("t", r.Date);
            remaining = (int)(await cmd.ExecuteScalarAsync(ct))!;
        }

        await using (var cmd = new NpgsqlCommand(
            "UPDATE budget_daily SET reserved_usd = reserved_usd - @max, used_usd = used_usd + @actual WHERE budget_date = @t",
            conn, tx))
        {
            cmd.Parameters.AddWithValue("max", r.MaxCostUsd);
            cmd.Parameters.AddWithValue("actual", RoundUp(actualCostUsd));
            cmd.Parameters.AddWithValue("t", r.Date);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return remaining;
    }

    /// <summary>金額欄位是 numeric(12,6)：無條件進位到小數 6 位，寧可多算不可少算。</summary>
    private static decimal RoundUp(decimal usd) => Math.Ceiling(usd * 1_000_000m) / 1_000_000m;

    private static NpgsqlBatchCommand Cmd(string sql, params (string Name, object Value)[] args)
    {
        var cmd = new NpgsqlBatchCommand(sql);
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        return cmd;
    }
}

public sealed record Reservation(string DeviceId, DateOnly Date, decimal MaxCostUsd);

public sealed class ReserveResult
{
    public static readonly ReserveResult DeviceQuotaExceeded = new() { Failure = ReserveFailure.DeviceQuotaExceeded };
    public static readonly ReserveResult BudgetExceeded = new() { Failure = ReserveFailure.BudgetExceeded };

    public Reservation? Reservation { get; private init; }

    public ReserveFailure? Failure { get; private init; }

    public static ReserveResult Ok(Reservation r) => new() { Reservation = r };
}

public enum ReserveFailure
{
    DeviceQuotaExceeded,
    BudgetExceeded,
}

internal static class NpgsqlBatchExtensions
{
    /// <summary>執行 batch，回傳「最後一個有結果的指令」的第一欄；沒有任何列回傳 null。</summary>
    public static async Task<object?> ExecuteScalarOrNullAsync(this NpgsqlBatch batch, CancellationToken ct)
    {
        await using var reader = await batch.ExecuteReaderAsync(ct);
        object? value = null;
        do
        {
            if (reader.FieldCount > 0 && await reader.ReadAsync(ct))
            {
                value = reader.GetValue(0);
            }
        }
        while (await reader.NextResultAsync(ct));

        return value;
    }
}
