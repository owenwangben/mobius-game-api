using System.Net;
using MobiusGame.Api.Tests.Infrastructure;
using MobiusGame.Api.Upstream;

namespace MobiusGame.Api.Tests;

[Collection(DbCollection.Name)]
public class IdempotencyTests(PostgresFixture db)
{
    private const string NpcUrl = "/api/Narrative/NpcTalk";
    private const string OkReply = """{"text":"我在巡邏。","cited_facts":["F_A"],"intents":[]}""";

    [Fact]
    public async Task Retry_with_same_key_replays_response_without_charging_again()
    {
        var llm = new StubLlm(OkReply);
        using var api = new ApiFactory(db, llm);
        var (client, deviceId) = await api.CreateDeviceClientAsync();
        var rq = TestData.NpcRq("F_A");

        var first = await client.PostIdempotentAsync(NpcUrl, rq, key: "k-1");
        var second = await client.PostIdempotentAsync(NpcUrl, rq, key: "k-1");

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(await first.Content.ReadAsStringAsync(), await second.Content.ReadAsStringAsync());
        Assert.False(first.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(1, llm.Calls);
        Assert.Equal((1, 0), await db.DeviceQuotaAsync(deviceId, api.TodayDate));
    }

    [Fact]
    public async Task Same_key_while_first_request_is_running_returns_409()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var llm = new StubLlm(OkReply) { Gate = gate };
        using var api = new ApiFactory(db, llm);
        var (client, _) = await api.CreateDeviceClientAsync();
        var rq = TestData.NpcRq("F_A");

        var firstTask = client.PostIdempotentAsync(NpcUrl, rq, key: "k-2");
        await llm.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = await client.PostIdempotentAsync(NpcUrl, rq, key: "k-2");
        gate.SetResult();
        var first = await firstTask;

        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(1, llm.Calls);
    }

    [Fact]
    public async Task Same_key_with_different_request_returns_422()
    {
        using var api = new ApiFactory(db, new StubLlm(OkReply));
        var (client, _) = await api.CreateDeviceClientAsync();

        await client.PostIdempotentAsync(NpcUrl, TestData.NpcRq("F_A"), key: "k-3");
        var other = TestData.NpcRq("F_A");
        var changed = new Models.NpcTalkRq { PlayerSays = "換一個問題", Npc = other.Npc, AllowedClaims = other.AllowedClaims };
        var res = await client.PostIdempotentAsync(NpcUrl, changed, key: "k-3");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, res.StatusCode);
    }

    [Fact]
    public async Task Failed_request_frees_the_key_so_it_can_be_retried()
    {
        using var failing = new ApiFactory(db, new StubLlm(new UpstreamException("upstream HTTP 500")));
        var (client, deviceId) = await failing.CreateDeviceClientAsync();

        var res = await client.PostIdempotentAsync(NpcUrl, TestData.NpcRq("F_A"), key: "k-4");

        Assert.Equal(HttpStatusCode.BadGateway, res.StatusCode);
        Assert.Equal(0L, await db.ScalarAsync<long>(
            "SELECT count(*) FROM idempotency_keys WHERE device_id = @d AND idem_key = 'k-4'", ("d", deviceId)));
    }

    [Fact]
    public async Task Keys_are_scoped_per_device()
    {
        var llm = new StubLlm(OkReply);
        using var api = new ApiFactory(db, llm);
        var (first, _) = await api.CreateDeviceClientAsync();
        var (second, _) = await api.CreateDeviceClientAsync();

        await first.PostIdempotentAsync(NpcUrl, TestData.NpcRq("F_A"), key: "shared");
        var res = await second.PostIdempotentAsync(NpcUrl, TestData.NpcRq("F_A"), key: "shared");

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.False(res.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal(2, llm.Calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Missing_key_returns_400(string? key)
    {
        var llm = new StubLlm(OkReply);
        using var api = new ApiFactory(db, llm);
        var (client, _) = await api.CreateDeviceClientAsync();

        var request = new HttpRequestMessage(HttpMethod.Post, NpcUrl) { Content = System.Net.Http.Json.JsonContent.Create(TestData.NpcRq("F_A")) };
        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        }

        var res = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal(0, llm.Calls);
    }
}
