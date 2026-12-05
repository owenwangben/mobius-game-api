using Microsoft.Extensions.Options;
using Npgsql;

namespace MobiusGame.Api.Billing;

/// <summary>
/// 額度的圈存 → 結算，做法比照銀行圈存：
/// 1. 圈存：呼叫 AI 前，先預扣裝置 1 次、全站預算「最大可能費用」，並寫一筆圈存明細。
/// 2. 結算：拿到實際 token 數後，刪除明細，把圈存轉成實際使用。
/// 3. 解圈：失敗時刪除明細、退回圈存，不記使用。
/// 4. 逾時解圈：程式在結算前當掉時，背景清理把過期的明細退回（<see cref="ReleaseExpiredAsync"/>）。
///
/// 額度檢查用「帶條件的單句 UPDATE」：檢查與扣減在同一句 SQL，
/// 資料庫的列鎖保證兩個請求不會同時通過檢查，不需要先 SELECT 再 UPDATE。
/// </summary>
public sealed class QuotaService(
    NpgsqlDataSource db,
    IOptions<QuotaOptions> quota,
    IOptions<PricingOptions> pricing,
    TimeProvider clock,
    ILogger<QuotaService> logger)
{
    public PricingOptions Pricing => pricing.Value;

    public async Task<ReserveResult> ReserveAsync(string deviceId, decimal maxCostUsd, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var date = DateOnly.FromDateTime(now.UtcDateTime);
        maxCostUsd = RoundUp(maxCostUsd);

        await using var conn = await db.OpenConnectionAsync(ct);

        // 裝置次數、全站預算、圈存明細放在同一個交易：任何一步不成立就整筆退回，不會只扣到一半
        await using var tx = await conn.BeginTransactionAsync(ct);

        await Exec(conn, tx, ct,
            "INSERT INTO device_quota_daily (device_id, quota_date, call_limit) VALUES (@d, @t, @limit) ON CONFLICT DO NOTHING",
            ("d", deviceId), ("t", date), ("limit", quota.Value.DeviceDailyCalls));
        var remaining = await Scalar<int?>(conn, tx, ct,
            """
            UPDATE device_quota_daily SET reserved = reserved + 1
             WHERE device_id = @d AND quota_date = @t AND used + reserved + 1 <= call_limit
            RETURNING call_limit - used - reserved
            """,
            ("d", deviceId), ("t", date));
        if (remaining is null)
        {
            return ReserveResult.DeviceQuotaExceeded; // 交易未提交，dispose 時回滾
        }

        await Exec(conn, tx, ct,
            "INSERT INTO budget_daily (budget_date, limit_usd) VALUES (@t, @limit) ON CONFLICT DO NOTHING",
            ("t", date), ("limit", quota.Value.BudgetDailyUsd));
        var budgetOk = await Scalar<int?>(conn, tx, ct,
            """
            UPDATE budget_daily SET reserved_usd = reserved_usd + @max
             WHERE budget_date = @t AND used_usd + reserved_usd + @max <= limit_usd
            RETURNING 1
            """,
            ("t", date), ("max", maxCostUsd));
        if (budgetOk is null)
        {
            return ReserveResult.BudgetExceeded; // 回滾後，剛才扣的裝置次數也一起退回
        }

        var id = Guid.CreateVersion7();
        await Exec(conn, tx, ct,
            "INSERT INTO quota_reservations (id, device_id, quota_date, max_cost_usd, created_at) VALUES (@id, @d, @t, @max, @now)",
            ("id", id), ("d", deviceId), ("t", date), ("max", maxCostUsd), ("now", now));

        await tx.CommitAsync(ct);
        return ReserveResult.Ok(new Reservation(id, deviceId, date, maxCostUsd));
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

    /// <summary>
    /// 退回建立時間早於 <paramref name="cutoff"/> 的圈存（程式在結算前中斷留下的）。
    /// 一句 SQL 完成：刪除明細，並依刪掉的明細扣回裝置與預算的圈存量。回傳退回幾筆。
    /// </summary>
    public async Task<int> ReleaseExpiredAsync(DateTimeOffset cutoff, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            """
            WITH expired AS (
                DELETE FROM quota_reservations WHERE created_at < @cutoff
                RETURNING device_id, quota_date, max_cost_usd
            ), dev AS (
                UPDATE device_quota_daily q SET reserved = q.reserved - e.cnt
                  FROM (SELECT device_id, quota_date, count(*)::int AS cnt FROM expired GROUP BY device_id, quota_date) e
                 WHERE q.device_id = e.device_id AND q.quota_date = e.quota_date
            ), bud AS (
                UPDATE budget_daily b SET reserved_usd = b.reserved_usd - e.total
                  FROM (SELECT quota_date, sum(max_cost_usd) AS total FROM expired GROUP BY quota_date) e
                 WHERE b.budget_date = e.quota_date
            )
            SELECT count(*)::int FROM expired
            """);
        cmd.Parameters.AddWithValue("cutoff", cutoff);
        return (int)(await cmd.ExecuteScalarAsync(ct))!;
    }

    private async Task<int> FinishAsync(Reservation r, bool chargeDevice, decimal actualCostUsd)
    {
        // 結算不受請求取消影響：已經圈存的一定要收尾
        var ct = CancellationToken.None;
        var charge = chargeDevice ? 1 : 0;
        var actual = RoundUp(actualCostUsd);

        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        // 先刪明細：刪得到，表示圈存還在，正常結算；
        // 刪不到，表示請求太久、已經被背景清理退回，只補記實際使用，不再扣圈存量。
        var stillReserved = await Scalar<int?>(conn, tx, ct,
            "DELETE FROM quota_reservations WHERE id = @id RETURNING 1", ("id", r.Id)) is not null;

        if (stillReserved)
        {
            await Exec(conn, tx, ct,
                "UPDATE device_quota_daily SET reserved = reserved - 1, used = used + @c WHERE device_id = @d AND quota_date = @t",
                ("c", charge), ("d", r.DeviceId), ("t", r.Date));
            await Exec(conn, tx, ct,
                "UPDATE budget_daily SET reserved_usd = reserved_usd - @max, used_usd = used_usd + @actual WHERE budget_date = @t",
                ("max", r.MaxCostUsd), ("actual", actual), ("t", r.Date));
        }
        else
        {
            // 圈存已被退回：裝置次數只在不會超過上限時才補扣（不能違反 CHECK）；費用一定照實記帳。
            // 錢已經花掉了，帳要記真的；所以這裡不檢查預算上限，全站預算可能因此略為超過。
            // 啟動時已檢查圈存時限比上游逾時長，正常情況不會走到這裡，走到就代表程式曾經卡住，要留下紀錄。
            logger.LogWarning(
                "Late settlement: reservation {ReservationId} had expired; recorded {CostUsd} USD without a reservation",
                r.Id, actual);
            await Exec(conn, tx, ct,
                """
                UPDATE device_quota_daily SET used = used + @c
                 WHERE device_id = @d AND quota_date = @t AND used + reserved + @c <= call_limit
                """,
                ("c", charge), ("d", r.DeviceId), ("t", r.Date));
            await Exec(conn, tx, ct,
                "UPDATE budget_daily SET used_usd = used_usd + @actual WHERE budget_date = @t",
                ("actual", actual), ("t", r.Date));
        }

        var remaining = await Scalar<int?>(conn, tx, ct,
            "SELECT call_limit - used - reserved FROM device_quota_daily WHERE device_id = @d AND quota_date = @t",
            ("d", r.DeviceId), ("t", r.Date));

        await tx.CommitAsync(ct);
        return remaining ?? 0;
    }

    /// <summary>金額欄位是 numeric(12,6)：無條件進位到小數 6 位，寧可多算不可少算。</summary>
    private static decimal RoundUp(decimal usd) => Math.Ceiling(usd * 1_000_000m) / 1_000_000m;

    private static async Task Exec(
        NpgsqlConnection conn, NpgsqlTransaction tx, CancellationToken ct, string sql, params (string Name, object Value)[] args)
    {
        await using var cmd = Command(conn, tx, sql, args);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<T?> Scalar<T>(
        NpgsqlConnection conn, NpgsqlTransaction tx, CancellationToken ct, string sql, params (string Name, object Value)[] args)
    {
        await using var cmd = Command(conn, tx, sql, args);
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is null or DBNull ? default : (T)value;
    }

    private static NpgsqlCommand Command(NpgsqlConnection conn, NpgsqlTransaction tx, string sql, (string Name, object Value)[] args)
    {
        var cmd = new NpgsqlCommand(sql, conn, tx);
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        return cmd;
    }
}

public sealed record Reservation(Guid Id, string DeviceId, DateOnly Date, decimal MaxCostUsd);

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
