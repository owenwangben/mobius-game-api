using Microsoft.Extensions.Options;
using MobiusGame.Api.Billing;
using Npgsql;

namespace MobiusGame.Api.Maintenance;

public sealed class MaintenanceOptions
{
    public const string Section = "Maintenance";

    /// <summary>多久清理一次；0 表示不自動執行（整合測試直接呼叫 <see cref="MaintenanceService.RunOnceAsync"/>）。</summary>
    public int IntervalSeconds { get; set; } = 30;

    /// <summary>圈存超過這個時間還沒結算，就視為程式中斷留下的，自動退回。要明顯大於上游逾時。</summary>
    public int ReservationTimeoutSeconds { get; set; } = 120;

    /// <summary>已完成的冪等紀錄保留多久。</summary>
    public int IdempotencyRetentionHours { get; set; } = 24;
}

/// <summary>
/// 背景清理：
/// 1. 退回逾時的圈存（程式在結算前中斷時，額度不會一直卡著）。
/// 2. 刪除過期的冪等紀錄（已完成超過保留時間、或處理中超過圈存時限）。
/// </summary>
public sealed class MaintenanceService(
    QuotaService quota,
    NpgsqlDataSource db,
    IOptions<MaintenanceOptions> options,
    TimeProvider clock,
    ILogger<MaintenanceService> logger) : BackgroundService
{
    public async Task<(int Reservations, int IdempotencyKeys)> RunOnceAsync(CancellationToken ct)
    {
        var opt = options.Value;
        var now = clock.GetUtcNow();
        var reservationCutoff = now.AddSeconds(-opt.ReservationTimeoutSeconds);

        var released = await quota.ReleaseExpiredAsync(reservationCutoff, ct);

        await using var cmd = db.CreateCommand(
            """
            DELETE FROM idempotency_keys
             WHERE (status = 'completed' AND created_at < @completedCutoff)
                OR (status = 'processing' AND created_at < @processingCutoff)
            """);
        cmd.Parameters.AddWithValue("completedCutoff", now.AddHours(-opt.IdempotencyRetentionHours));
        cmd.Parameters.AddWithValue("processingCutoff", reservationCutoff);
        var keys = await cmd.ExecuteNonQueryAsync(ct);

        if (released > 0)
        {
            logger.LogWarning("Released {Count} expired reservation(s)", released);
        }

        return (released, keys);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = options.Value.IntervalSeconds;
        if (interval <= 0)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(interval));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 清理失敗不影響服務，下一輪再試
                logger.LogError(ex, "Maintenance run failed");
            }
        }
    }
}
