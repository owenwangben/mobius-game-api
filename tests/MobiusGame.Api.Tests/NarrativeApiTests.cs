using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using MobiusGame.Api.Models;
using MobiusGame.Api.Narrative;
using MobiusGame.Api.Upstream;

namespace MobiusGame.Api.Tests;

/// <summary>
/// 整合測試：跑完整的 ASP.NET Core 管線（路由、模型驗證、錯誤格式），上游 AI 用假的取代。
/// </summary>
public class NarrativeApiTests
{
    private static HttpClient CreateClient(ILlmClient llm)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            // M1 的 API 不連資料庫；給一個格式正確的連線字串讓程式能啟動
            b.UseSetting("ConnectionStrings:Default", "Host=localhost;Database=unused;Username=x;Password=x");
            b.ConfigureTestServices(s => s.AddSingleton(llm));
        });
        return factory.CreateClient();
    }

    [Fact]
    public async Task NpcTalk_returns_validated_reply()
    {
        var client = CreateClient(new StubLlm("""{"text":"我在巡邏。","cited_facts":["F_A"],"intents":[]}"""));

        var res = await client.PostAsJsonAsync("/api/Narrative/NpcTalk", TestData.NpcRq("F_A"));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var rs = await res.Content.ReadFromJsonAsync<NpcTalkRs>();
        Assert.Equal("我在巡邏。", rs!.Text);
        Assert.Equal(["F_A"], rs.CitedFacts);
    }

    [Fact]
    public async Task NpcTalk_response_has_no_intents_field()
    {
        var client = CreateClient(new StubLlm("""{"text":"我在巡邏。","cited_facts":[],"intents":[]}"""));

        var json = await (await client.PostAsJsonAsync("/api/Narrative/NpcTalk", TestData.NpcRq())).Content.ReadAsStringAsync();

        Assert.False(JsonDocument.Parse(json).RootElement.TryGetProperty("intents", out _));
    }

    [Fact]
    public async Task NpcTalk_rejects_reply_citing_fact_not_allowed_with_502()
    {
        var client = CreateClient(new StubLlm("""{"text":"我知道一切。","cited_facts":["F_SECRET"]}"""));

        var res = await client.PostAsJsonAsync("/api/Narrative/NpcTalk", TestData.NpcRq("F_A"));

        Assert.Equal(HttpStatusCode.BadGateway, res.StatusCode);
        using var problem = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal("cited fact not allowed: F_SECRET", problem.RootElement.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Upstream_failure_returns_502()
    {
        var client = CreateClient(new StubLlm(new UpstreamException("upstream HTTP 500")));

        var res = await client.PostAsJsonAsync("/api/Narrative/Investigate", TestData.InvestigateRq());

        Assert.Equal(HttpStatusCode.BadGateway, res.StatusCode);
    }

    [Fact]
    public async Task Investigate_returns_intents()
    {
        var client = CreateClient(new StubLlm("""{"text":"","cited_facts":[],"intents":[{"type":"locate","target":"ledger"}]}"""));

        var res = await client.PostAsJsonAsync("/api/Narrative/Investigate", TestData.InvestigateRq());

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
        var client = CreateClient(llm);

        var res = await client.PostAsync("/api/Narrative/NpcTalk", new StringContent(body, System.Text.Encoding.UTF8, "application/json"));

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
        var client = CreateClient(new StubLlm("{}"));

        var res = await client.PostAsJsonAsync("/api/Narrative/NpcTalk", tooLong);

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Get_is_not_allowed_on_business_api()
    {
        var client = CreateClient(new StubLlm("{}"));

        var res = await client.GetAsync("/api/Narrative/NpcTalk");

        Assert.Equal(HttpStatusCode.MethodNotAllowed, res.StatusCode);
    }

    private sealed class StubLlm : ILlmClient
    {
        private readonly string? _reply;
        private readonly UpstreamException? _error;

        public StubLlm(string reply) => _reply = reply;

        public StubLlm(UpstreamException error) => _error = error;

        public int Calls { get; private set; }

        public Task<string> CompleteAsync(Prompt prompt, CancellationToken cancellationToken)
        {
            Calls++;
            return _error is not null ? Task.FromException<string>(_error) : Task.FromResult(_reply!);
        }
    }
}
