using Npgsql;

namespace MobiusGame.Api.Audit;

/// <summary>一筆稽核紀錄。不含玩家輸入原文，只有字數。</summary>
public sealed class RequestLogEntry
{
    public required DateTimeOffset CreatedAt { get; init; }

    public required string DeviceId { get; init; }

    public required string Endpoint { get; init; }

    public string? NpcId { get; init; }

    public required int PlayerSaysLength { get; init; }

    public string Result { get; set; } = RequestResult.Error;

    public string? Reason { get; set; }

    public int? InputTokens { get; set; }

    public int? OutputTokens { get; set; }

    public decimal CostUsd { get; set; }

    public int LatencyMs { get; set; }
}

public static class RequestResult
{
    public const string Ok = "ok";
    public const string Rejected = "rejected";
    public const string UpstreamError = "upstream_error";
    public const string CircuitOpen = "circuit_open";
    public const string QuotaExceeded = "quota_exceeded";
    public const string BudgetExceeded = "budget_exceeded";
    public const string Cancelled = "cancelled";
    public const string Error = "error";
}

public sealed class RequestLogStore(NpgsqlDataSource db, ILogger<RequestLogStore> logger)
{
    /// <summary>
    /// 寫入稽核紀錄。寫入失敗只記錯誤、不影響回應：
    /// 費用已由圈存結算記在 budget_daily，這裡是明細與分析用途，優先保住遊戲的可用性。
    /// </summary>
    public async Task WriteAsync(RequestLogEntry e)
    {
        try
        {
            await using var cmd = db.CreateCommand(
                """
                INSERT INTO request_log
                    (created_at, device_id, endpoint, npc_id, player_says_length, result, reason,
                     input_tokens, output_tokens, cost_usd, latency_ms)
                VALUES (@created, @device, @endpoint, @npc, @len, @result, @reason, @in, @out, @cost, @latency)
                """);
            cmd.Parameters.AddWithValue("created", e.CreatedAt);
            cmd.Parameters.AddWithValue("device", e.DeviceId);
            cmd.Parameters.AddWithValue("endpoint", e.Endpoint);
            cmd.Parameters.AddWithValue("npc", (object?)e.NpcId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("len", e.PlayerSaysLength);
            cmd.Parameters.AddWithValue("result", e.Result);
            cmd.Parameters.AddWithValue("reason", (object?)Truncate(e.Reason, 200) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("in", (object?)e.InputTokens ?? DBNull.Value);
            cmd.Parameters.AddWithValue("out", (object?)e.OutputTokens ?? DBNull.Value);
            cmd.Parameters.AddWithValue("cost", Math.Ceiling(e.CostUsd * 1_000_000m) / 1_000_000m);
            cmd.Parameters.AddWithValue("latency", e.LatencyMs);
            await cmd.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to write request_log ({Endpoint}, {Result})", e.Endpoint, e.Result);
        }
    }

    private static string? Truncate(string? s, int max) => s is null || s.Length <= max ? s : s[..max];
}
