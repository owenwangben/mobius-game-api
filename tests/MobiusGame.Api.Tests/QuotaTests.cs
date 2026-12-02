using System.Net;
using MobiusGame.Api.Tests.Infrastructure;
using MobiusGame.Api.Upstream;

namespace MobiusGame.Api.Tests;

/// <summary>
/// 額度圈存／結算。每個測試都直接查資料庫，確認「帳是平的」：沒有殘留的圈存、使用量與成功筆數一致。
/// </summary>
[Collection(DbCollection.Name)]
public class QuotaTests(PostgresFixture db)
{
    private const string NpcUrl = "/api/Narrative/NpcTalk";
    private const string OkReply = """{"text":"我在巡邏。","cited_facts":["F_A"],"intents":[]}""";

    // StubLlm 預設 100 input + 50 output tokens；預設單價 1 / 5 美元每百萬 token
    private const decimal StubCost = (100 * 1.00m + 50 * 5.00m) / 1_000_000m;

    /// <summary>
    /// M2 檢查點：額度只剩 3 次時同時送 10 個請求，剛好 3 個成功、7 個 429，資料庫的已用次數是 3。
    /// </summary>
    [Fact]
    public async Task Concurrent_requests_never_exceed_device_quota()
    {
        var llm = new StubLlm(OkReply) { Delay = TimeSpan.FromMilliseconds(100) };
        using var api = new ApiFactory(db, llm, new Dictionary<string, string?> { ["Quota:DeviceDailyCalls"] = "3" });
        var (client, deviceId) = await api.CreateDeviceClientAsync();

        var results = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => client.PostIdempotentAsync(NpcUrl, TestData.NpcRq("F_A"))));

        Assert.Equal(3, results.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(7, results.Count(r => r.StatusCode == HttpStatusCode.TooManyRequests));
        Assert.Equal(3, llm.Calls);
        Assert.Equal((3, 0), await db.DeviceQuotaAsync(deviceId, api.TodayDate));
        Assert.Equal((3 * StubCost, 0m), await db.BudgetAsync(api.TodayDate));
    }

    [Fact]
    public async Task Quota_exceeded_response_has_retry_after_until_next_utc_midnight()
    {
        using var api = new ApiFactory(db, new StubLlm(OkReply), new Dictionary<string, string?> { ["Quota:DeviceDailyCalls"] = "0" });
        var (client, _) = await api.CreateDeviceClientAsync();

        var res = await client.PostIdempotentAsync(NpcUrl, TestData.NpcRq("F_A"));

        Assert.Equal(HttpStatusCode.TooManyRequests, res.StatusCode);
        // ApiFactory 的「現在」是 UTC 12:00，距離下一個 UTC 午夜 12 小時
        Assert.Equal(TimeSpan.FromHours(12), res.Headers.RetryAfter!.Delta);
    }

    [Fact]
    public async Task Quotas_are_per_device()
    {
        using var api = new ApiFactory(db, new StubLlm(OkReply), new Dictionary<string, string?> { ["Quota:DeviceDailyCalls"] = "1" });
        var (first, _) = await api.CreateDeviceClientAsync();
        var (second, _) = await api.CreateDeviceClientAsync();

        Assert.Equal(HttpStatusCode.OK, (await first.PostIdempotentAsync(NpcUrl, TestData.NpcRq("F_A"))).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await first.PostIdempotentAsync(NpcUrl, TestData.NpcRq("F_A"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await second.PostIdempotentAsync(NpcUrl, TestData.NpcRq("F_A"))).StatusCode);
    }

    [Fact]
    public async Task Budget_exhausted_returns_503_and_gives_back_device_reservation()
    {
        var llm = new StubLlm(OkReply);
        using var api = new ApiFactory(db, llm, new Dictionary<string, string?> { ["Quota:BudgetDailyUsd"] = "0" });
        var (client, deviceId) = await api.CreateDeviceClientAsync();

        var res = await client.PostIdempotentAsync(NpcUrl, TestData.NpcRq("F_A"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
        Assert.Equal(0, llm.Calls);
        Assert.Equal((0, 0), await db.DeviceQuotaAsync(deviceId, api.TodayDate));
    }

    [Fact]
    public async Task Successful_call_settles_actual_cost_and_releases_reservation()
    {
        using var api = new ApiFactory(db, new StubLlm(OkReply));
        var (client, deviceId) = await api.CreateDeviceClientAsync();

        await client.PostIdempotentAsync(NpcUrl, TestData.NpcRq("F_A"));

        Assert.Equal((1, 0), await db.DeviceQuotaAsync(deviceId, api.TodayDate));
        Assert.Equal((StubCost, 0m), await db.BudgetAsync(api.TodayDate));
    }

    [Fact]
    public async Task Rejected_reply_charges_cost_but_not_device_quota()
    {
        using var api = new ApiFactory(db, new StubLlm("""{"text":"我知道一切。","cited_facts":["F_SECRET"]}"""));
        var (client, deviceId) = await api.CreateDeviceClientAsync();

        var res = await client.PostIdempotentAsync(NpcUrl, TestData.NpcRq("F_A"));

        Assert.Equal(HttpStatusCode.BadGateway, res.StatusCode);
        Assert.Equal((0, 0), await db.DeviceQuotaAsync(deviceId, api.TodayDate));
        Assert.Equal((StubCost, 0m), await db.BudgetAsync(api.TodayDate));
    }

    [Fact]
    public async Task Upstream_failure_releases_everything()
    {
        using var api = new ApiFactory(db, new StubLlm(new UpstreamException("upstream timeout")));
        var (client, deviceId) = await api.CreateDeviceClientAsync();

        var res = await client.PostIdempotentAsync(NpcUrl, TestData.NpcRq("F_A"));

        Assert.Equal(HttpStatusCode.BadGateway, res.StatusCode);
        Assert.Equal((0, 0), await db.DeviceQuotaAsync(deviceId, api.TodayDate));
        Assert.Equal((0m, 0m), await db.BudgetAsync(api.TodayDate));
    }
}
