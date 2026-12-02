using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using MobiusGame.Api.Models;
using MobiusGame.Api.Tests.Infrastructure;
using MobiusGame.Api.Upstream;

namespace MobiusGame.Api.Tests;

/// <summary>
/// 整合測試：跑完整的 ASP.NET Core 管線（驗證、路由、模型驗證、錯誤格式）與真的資料庫，上游 AI 用假的取代。
/// </summary>
[Collection(DbCollection.Name)]
public class NarrativeApiTests(PostgresFixture db)
{
    private const string NpcUrl = "/api/Narrative/NpcTalk";
    private const string InvestigateUrl = "/api/Narrative/Investigate";

    [Fact]
    public async Task NpcTalk_returns_validated_reply_with_remaining_quota()
    {
        using var api = new ApiFactory(db, new StubLlm("""{"text":"我在巡邏。","cited_facts":["F_A"],"intents":[]}"""));
        var (client, _) = await api.CreateDeviceClientAsync();

        var res = await client.PostIdempotentAsync(NpcUrl, TestData.NpcRq("F_A"));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var rs = await res.Content.ReadFromJsonAsync<NpcTalkRs>();
        Assert.Equal("我在巡邏。", rs!.Text);
        Assert.Equal(["F_A"], rs.CitedFacts);
        Assert.Equal(29, rs.Quota.RemainingToday);
    }

    [Fact]
    public async Task NpcTalk_response_has_no_intents_field()
    {
        using var api = new ApiFactory(db, new StubLlm("""{"text":"我在巡邏。","cited_facts":[],"intents":[]}"""));
        var (client, _) = await api.CreateDeviceClientAsync();

        var json = await (await client.PostIdempotentAsync(NpcUrl, TestData.NpcRq())).Content.ReadAsStringAsync();

        Assert.False(JsonDocument.Parse(json).RootElement.TryGetProperty("intents", out _));
    }

    [Fact]
    public async Task NpcTalk_rejects_reply_citing_fact_not_allowed_with_502()
    {
        using var api = new ApiFactory(db, new StubLlm("""{"text":"我知道一切。","cited_facts":["F_SECRET"]}"""));
        var (client, _) = await api.CreateDeviceClientAsync();

        var res = await client.PostIdempotentAsync(NpcUrl, TestData.NpcRq("F_A"));

        Assert.Equal(HttpStatusCode.BadGateway, res.StatusCode);
        using var problem = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal("cited fact not allowed: F_SECRET", problem.RootElement.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Upstream_failure_returns_502()
    {
        using var api = new ApiFactory(db, new StubLlm(new UpstreamException("upstream HTTP 500")));
        var (client, _) = await api.CreateDeviceClientAsync();

        var res = await client.PostIdempotentAsync(InvestigateUrl, TestData.InvestigateRq());

        Assert.Equal(HttpStatusCode.BadGateway, res.StatusCode);
    }

    [Fact]
    public async Task Investigate_returns_intents()
    {
        using var api = new ApiFactory(db, new StubLlm("""{"text":"","cited_facts":[],"intents":[{"type":"locate","target":"ledger"}]}"""));
        var (client, _) = await api.CreateDeviceClientAsync();

        var res = await client.PostIdempotentAsync(InvestigateUrl, TestData.InvestigateRq());

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var rs = await res.Content.ReadFromJsonAsync<InvestigateRs>();
        Assert.Equal("locate", rs!.Intents.Single().Type);
    }

    [Theory]
    [InlineData("""{"playerSays":"","npc":{"id":"g","name":"n"},"allowedClaims":[]}""")]
    [InlineData("""{"playerSays":"hi","allowedClaims":[]}""")]
    [InlineData("""{"playerSays":"hi","npc":{"id":"g","name":"n"},"allowedClaims":[{"factId":"F","stance":"maybe","say":"s"}]}""")]
    public async Task Invalid_request_returns_400_without_calling_upstream(string body)
    {
        var llm = new StubLlm("{}");
        using var api = new ApiFactory(db, llm);
        var (client, _) = await api.CreateDeviceClientAsync();

        var request = new HttpRequestMessage(HttpMethod.Post, NpcUrl) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var res = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal(0, llm.Calls);
    }

    [Fact]
    public async Task Player_text_over_limit_returns_400()
    {
        var rq = TestData.NpcRq("F_A");
        var tooLong = new NpcTalkRq
        {
            PlayerSays = new string('問', NarrativeLimits.MaxPlayerSaysLength + 1),
            Npc = rq.Npc,
            AllowedClaims = rq.AllowedClaims,
        };
        using var api = new ApiFactory(db, new StubLlm("{}"));
        var (client, _) = await api.CreateDeviceClientAsync();

        var res = await client.PostIdempotentAsync(NpcUrl, tooLong);

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Get_is_not_allowed_on_business_api()
    {
        using var api = new ApiFactory(db, new StubLlm("{}"));
        var (client, _) = await api.CreateDeviceClientAsync();

        var res = await client.GetAsync(NpcUrl);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, res.StatusCode);
    }
}
