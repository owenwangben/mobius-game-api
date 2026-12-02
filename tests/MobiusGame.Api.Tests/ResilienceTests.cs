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
