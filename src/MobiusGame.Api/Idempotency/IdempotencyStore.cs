using Npgsql;

namespace MobiusGame.Api.Idempotency;

/// <summary>
/// 冪等紀錄。主鍵是 (裝置, Idempotency-Key)，不同裝置的 key 互不影響。
/// </summary>
public sealed class IdempotencyStore(NpgsqlDataSource db, TimeProvider clock)
{
    /// <summary>
    /// 嘗試佔用這個 key。成功佔用回傳 <see cref="BeginResult.Started"/>；
    /// 已經有人用過時，回傳目前的狀態讓呼叫端決定怎麼回應。
    /// </summary>
    public async Task<BeginResult> TryBeginAsync(string deviceId, string key, string requestHash, CancellationToken ct)
    {
        // INSERT ... ON CONFLICT DO NOTHING：兩個相同 key 的請求同時到，只有一個能插入成功
        await using (var insert = db.CreateCommand(
            """
            INSERT INTO idempotency_keys (device_id, idem_key, request_hash, status, created_at)
            VALUES (@d, @k, @h, 'processing', @now)
            ON CONFLICT DO NOTHING
            """))
        {
            insert.Parameters.AddWithValue("d", deviceId);
            insert.Parameters.AddWithValue("k", key);
            insert.Parameters.AddWithValue("h", requestHash);
            insert.Parameters.AddWithValue("now", clock.GetUtcNow());
            if (await insert.ExecuteNonQueryAsync(ct) == 1)
            {
                return BeginResult.Started;
            }
        }

        await using var select = db.CreateCommand(
            "SELECT request_hash, status, response_body FROM idempotency_keys WHERE device_id = @d AND idem_key = @k");
        select.Parameters.AddWithValue("d", deviceId);
        select.Parameters.AddWithValue("k", key);
        await using var reader = await select.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            // 插入失敗後又被刪掉（前一個請求剛好失敗並釋放）：請客戶端重送
            return BeginResult.InProgress;
        }

        if (reader.GetString(0) != requestHash)
        {
            return BeginResult.Mismatch;
        }

        return reader.GetString(1) == "completed"
            ? BeginResult.Replay(reader.GetString(2))
            : BeginResult.InProgress;
    }

    /// <summary>成功：記下回應內容，之後同一個 key 直接回傳這份結果。</summary>
    public async Task CompleteAsync(string deviceId, string key, string responseBody)
    {
        await using var cmd = db.CreateCommand(
            "UPDATE idempotency_keys SET status = 'completed', response_body = @b WHERE device_id = @d AND idem_key = @k");
        cmd.Parameters.AddWithValue("b", responseBody);
        cmd.Parameters.AddWithValue("d", deviceId);
        cmd.Parameters.AddWithValue("k", key);
        await cmd.ExecuteNonQueryAsync(CancellationToken.None);
    }

    /// <summary>失敗（沒有扣到額度）：刪掉紀錄，讓客戶端可以用同一個 key 重試。</summary>
    public async Task ReleaseAsync(string deviceId, string key)
    {
        await using var cmd = db.CreateCommand(
            "DELETE FROM idempotency_keys WHERE device_id = @d AND idem_key = @k AND status = 'processing'");
        cmd.Parameters.AddWithValue("d", deviceId);
        cmd.Parameters.AddWithValue("k", key);
        await cmd.ExecuteNonQueryAsync(CancellationToken.None);
    }
}

public sealed class BeginResult
{
    public static readonly BeginResult Started = new() { Kind = BeginKind.Started };
    public static readonly BeginResult InProgress = new() { Kind = BeginKind.InProgress };
    public static readonly BeginResult Mismatch = new() { Kind = BeginKind.Mismatch };

    public BeginKind Kind { get; private init; }

    public string? StoredResponse { get; private init; }

    public static BeginResult Replay(string body) => new() { Kind = BeginKind.Replay, StoredResponse = body };
}

public enum BeginKind
{
    Started,
    InProgress,
    Mismatch,
    Replay,
}
