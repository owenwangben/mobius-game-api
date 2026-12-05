using System.Net;
using Microsoft.Extensions.DependencyInjection;
using MobiusGame.Api.Maintenance;
using MobiusGame.Api.Tests.Infrastructure;
using MobiusGame.Api.Upstream;

namespace MobiusGame.Api.Tests;

/// <summary>M3：熔斷、稽核 log、逾時圈存的自動退回。</summary>
[Collection(DbCollection.Name)]
public class ResilienceTests(PostgresFixture db)
{
    private const string NpcUrl = "/api/Narrative/NpcTalk";
    private const string OkReply = """{"text":"我在巡邏。","cited_facts":["F_A"],"intents":[]}""";

    /// <summary>
    /// M3 檢查點：上游一直回 500 時，連續失敗 N 次後，第 N+1 個請求直接回 503，不再呼叫上游；
    /// request_log 有對應紀錄。
    /// </summary>
    [Fact]
    public async Task Circuit_opens_after_consecutive_upstream_failures()
    {
        var llm = new StubLlm(new UpstreamException("upstream HTTP 500"));
        using var api = new ApiFactory(db, llm, new Dictionary<string, string?> { ["CircuitBreaker:FailureThreshold"] = "3" });
        var (client, deviceId) = await api.CreateDeviceClientAsync();

        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
        {
            codes.Add((await client.PostIdempotentAsync(NpcUrl, TestData.NpcRq("F_A"))).StatusCode);
        }

        Assert.Equal([HttpStatusCode.BadGateway, HttpStatusCode.BadGateway, HttpStatusCode.BadGateway, HttpStatusCode.ServiceUnavailable], codes);
        Assert.Equal(3, llm.Calls);

        var results = await LogResults(deviceId);
        Assert.Equal(["upstream_error", "upstream_error", "upstream_error", "circuit_open"], results);

        // 熔斷中的請求沒有圈存、沒有扣額度
        Assert.Equal((0, 0), await db.DeviceQuotaAsync(deviceId, api.TodayDate));
    }

    [Fact]
    public async Task Circuit_open_response_has_retry_after_and_health_reports_degraded()
    {
        using var api = new ApiFactory(db, new StubLlm(new UpstreamException("upstream timeout")),
            new Dictionary<string, string?> { ["CircuitBreaker:FailureThreshold"] = "1", ["CircuitBreaker:BreakSeconds"] = "30" });
        var (client, _) = await api.CreateDeviceClientAsync();

        await client.PostIdempotentAsync(NpcUrl, TestData.NpcRq("F_A"));
        var res = await client.PostIdempotentAsync(NpcUrl, TestData.NpcRq("F_A"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(30), res.Headers.RetryAfter!.Delta);
        Assert.Contains("Degraded", await api.CreateClient().GetStringAsync("/health"));
    }

    [Fact]
    public async Task Successful_request_is_logged_with_tokens_cost_and_no_player_text()
    {
        using var api = new ApiFactory(db, new StubLlm(OkReply, inputTokens: 100, outputTokens: 50));
        var (client, deviceId) = await api.CreateDeviceClientAsync();
        var rq = TestData.NpcRq("F_A");

        await client.PostIdempotentAsync(NpcUrl, rq);

        await using var cmd = db.DataSource.CreateCommand(
            """
            SELECT endpoint, npc_id, player_says_length, result, input_tokens, output_tokens, cost_usd, latency_ms
              FROM request_log WHERE device_id = @d
            """);
        cmd.Parameters.AddWithValue("d", deviceId);
        await using var r = await cmd.ExecuteReaderAsync();
        Assert.True(await r.ReadAsync());
        Assert.Equal("NpcTalk", r.GetString(0));
        Assert.Equal("guard", r.GetString(1));
        Assert.Equal(rq.PlayerSays.Length, r.GetInt32(2));
        Assert.Equal("ok", r.GetString(3));
        Assert.Equal(100, r.GetInt32(4));
        Assert.Equal(50, r.GetInt32(5));
        Assert.Equal(0.00035m, r.GetDecimal(6));
        Assert.True(r.GetInt32(7) >= 0);
        Assert.False(await r.ReadAsync());
    }

    [Fact]
    public async Task Refused_requests_are_logged_too()
    {
        using var api = new ApiFactory(db, new StubLlm(OkReply), new Dictionary<string, string?> { ["Quota:DeviceDailyCalls"] = "1" });
        var (client, deviceId) = await api.CreateDeviceClientAsync();

        await client.PostIdempotentAsync(NpcUrl, TestData.NpcRq("F_A"));
        await client.PostIdempotentAsync(NpcUrl, TestData.NpcRq("F_A"));

        Assert.Equal(["ok", "quota_exceeded"], await LogResults(deviceId));
    }

    /// <summary>
    /// 程式在結算前卡住：背景清理把逾時的圈存退回，額度不會一直被占住；
    /// 卡住的請求後來完成時，照實際使用補記，帳仍然是平的。
    /// </summary>
    [Fact]
    public async Task Expired_reservation_is_released_and_late_settlement_still_balances()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var llm = new StubLlm(OkReply) { Gate = gate };
        using var api = new ApiFactory(db, llm, new Dictionary<string, string?> { ["Quota:DeviceDailyCalls"] = "1" });
        var (client, deviceId) = await api.CreateDeviceClientAsync();
        var maintenance = api.Services.GetRequiredService<MaintenanceService>();

        var stuck = client.PostIdempotentAsync(NpcUrl, TestData.NpcRq("F_A"));
        await llm.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((0, 1), await db.DeviceQuotaAsync(deviceId, api.TodayDate));

        // 還沒逾時：不退回
        Assert.Equal(0, (await maintenance.RunOnceAsync(CancellationToken.None)).Reservations);

        // 超過圈存時限（預設 120 秒）：退回
        api.Clock.Advance(TimeSpan.FromMinutes(3));
        Assert.Equal(1, (await maintenance.RunOnceAsync(CancellationToken.None)).Reservations);
        Assert.Equal((0, 0), await db.DeviceQuotaAsync(deviceId, api.TodayDate));
        Assert.Equal(0m, (await db.BudgetAsync(api.TodayDate)).Reserved);

        // 卡住的請求完成：補記實際使用
        gate.SetResult();
        Assert.Equal(HttpStatusCode.OK, (await stuck).StatusCode);
        Assert.Equal((1, 0), await db.DeviceQuotaAsync(deviceId, api.TodayDate));
        Assert.Equal(0L, await db.ScalarAsync<long>("SELECT count(*) FROM quota_reservations WHERE device_id = @d", ("d", deviceId)));
    }

    /// <summary>
    /// 玩家等 AI 等到一半斷線（關遊戲、切網路）：上游可能已經開始計費，所以呼叫照樣跑完、照實結算；
    /// 回應記進冪等紀錄，同一個 key 重送時直接拿到結果，不會再呼叫一次 AI、再付一次錢。
    /// </summary>
    [Fact]
    public async Task Client_disconnect_during_upstream_call_still_settles_and_replays()
    {
        var llm = new StubLlm(OkReply, inputTokens: 100, outputTokens: 50) { Delay = TimeSpan.FromSeconds(1) };
        using var api = new ApiFactory(db, llm);
        var (client, deviceId) = await api.CreateDeviceClientAsync();
        var rq = TestData.NpcRq("F_A");

        using var disconnect = new CancellationTokenSource();
        var first = client.PostIdempotentAsync(NpcUrl, rq, key: "drop-1", ct: disconnect.Token);
        await llm.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await disconnect.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        // 伺服器端仍在處理：等它寫完冪等紀錄
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (await db.ScalarAsync<string?>(
                   "SELECT status FROM idempotency_keys WHERE device_id = @d AND idem_key = 'drop-1'", ("d", deviceId)) != "completed")
        {
            Assert.True(DateTime.UtcNow < deadline, "server did not finish the abandoned request");
            await Task.Delay(50);
        }

        Assert.Equal((1, 0), await db.DeviceQuotaAsync(deviceId, api.TodayDate));
        Assert.Equal((0.00035m, 0m), await db.BudgetAsync(api.TodayDate));
        Assert.Equal(["ok"], await LogResults(deviceId));

        var retry = await client.PostIdempotentAsync(NpcUrl, rq, key: "drop-1");
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.True(retry.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal(1, llm.Calls);
    }

    /// <summary>
    /// 圈存時限必須明顯長於上游逾時：否則還在等 AI 的正常請求，圈存就會被背景清理退回，
    /// 之後的結算只能補記，全站預算可能被超過。設定錯了直接不讓程式啟動。
    /// </summary>
    [Fact]
    public void Startup_fails_when_reservation_timeout_is_not_longer_than_upstream_timeout()
    {
        using var api = new ApiFactory(db, new StubLlm(OkReply), new Dictionary<string, string?>
        {
            ["Upstream:TimeoutSeconds"] = "120",
            ["Maintenance:ReservationTimeoutSeconds"] = "120",
        });

        var ex = Record.Exception(() => api.CreateClient());

        Assert.NotNull(ex);
        Assert.Contains("ReservationTimeoutSeconds", ex.ToString());
    }

    [Fact]
    public async Task Old_idempotency_records_are_cleaned_up()
    {
        using var api = new ApiFactory(db, new StubLlm(OkReply));
        var (client, deviceId) = await api.CreateDeviceClientAsync();
        await client.PostIdempotentAsync(NpcUrl, TestData.NpcRq("F_A"), key: "old");
        var maintenance = api.Services.GetRequiredService<MaintenanceService>();

        api.Clock.Advance(TimeSpan.FromHours(25));
        await maintenance.RunOnceAsync(CancellationToken.None);

        Assert.Equal(0L, await db.ScalarAsync<long>(
            "SELECT count(*) FROM idempotency_keys WHERE device_id = @d", ("d", deviceId)));
    }

    private async Task<List<string>> LogResults(string deviceId)
    {
        await using var cmd = db.DataSource.CreateCommand("SELECT result FROM request_log WHERE device_id = @d ORDER BY id");
        cmd.Parameters.AddWithValue("d", deviceId);
        await using var r = await cmd.ExecuteReaderAsync();
        var list = new List<string>();
        while (await r.ReadAsync())
        {
            list.Add(r.GetString(0));
        }

        return list;
    }
}
