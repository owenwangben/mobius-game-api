using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using MobiusGame.Api.Auth;
using MobiusGame.Api.Models;
using MobiusGame.Api.Tests.Infrastructure;

namespace MobiusGame.Api.Tests;

[Collection(DbCollection.Name)]
public class AuthTests(PostgresFixture db)
{
    private const string NpcUrl = "/api/Narrative/NpcTalk";
    private static readonly StubLlm OkLlm = new("""{"text":"嗯。","cited_facts":[],"intents":[]}""");

    [Fact]
    public async Task RegisterDevice_returns_token_and_stores_only_its_hash()
    {
        using var api = new ApiFactory(db, OkLlm);
        var client = api.CreateClient();

        var res = await client.PostAsync("/api/Auth/RegisterDevice", null);

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var rs = (await res.Content.ReadFromJsonAsync<RegisterDeviceRs>())!;
        Assert.StartsWith("dev_", rs.DeviceId);
        Assert.StartsWith("mbx_", rs.Token);

        var stored = await db.ScalarAsync<string>("SELECT token_hash FROM devices WHERE id = @id", ("id", rs.DeviceId));
        Assert.Equal(Hashing.Sha256Hex(rs.Token), stored);
        Assert.NotEqual(rs.Token, stored);
    }

    [Fact]
    public async Task RegisterDevice_accepts_empty_json_body()
    {
        using var api = new ApiFactory(db, OkLlm);

        var res = await api.CreateClient().PostAsJsonAsync("/api/Auth/RegisterDevice", new { });

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    [Fact]
    public async Task Narrative_without_token_returns_401()
    {
        using var api = new ApiFactory(db, OkLlm);

        var res = await api.CreateClient().PostIdempotentAsync(NpcUrl, TestData.NpcRq());

        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task Narrative_with_unknown_token_returns_401()
    {
        using var api = new ApiFactory(db, OkLlm);
        var client = api.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "mbx_not-a-real-token");

        var res = await client.PostIdempotentAsync(NpcUrl, TestData.NpcRq());

        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task Blocked_device_returns_401()
    {
        using var api = new ApiFactory(db, OkLlm);
        var (client, deviceId) = await api.CreateDeviceClientAsync();
        await db.ScalarAsync<object>("UPDATE devices SET status = 'blocked' WHERE id = @id", ("id", deviceId));

        var res = await client.PostIdempotentAsync(NpcUrl, TestData.NpcRq());

        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task Registrations_from_same_address_are_limited_even_when_concurrent()
    {
        using var api = new ApiFactory(db, OkLlm, new Dictionary<string, string?>
        {
            ["Registration:MaxDevicesPerIpPerHour"] = "2",
        });
        var client = api.CreateClient();

        var results = await Task.WhenAll(Enumerable.Range(0, 6)
            .Select(_ => client.PostAsync("/api/Auth/RegisterDevice", null)));

        Assert.Equal(2, results.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(4, results.Count(r => r.StatusCode == HttpStatusCode.TooManyRequests));
    }

    /// <summary>
    /// 放在反向代理（Cloudflare Tunnel、Nginx）後面：連進來的都是代理的 IP。
    /// 代理在信任清單內時，改用 X-Forwarded-For 的玩家 IP 計算註冊上限，不同玩家不會共用一個額度。
    /// </summary>
    [Fact]
    public async Task Behind_trusted_proxy_registration_limit_uses_forwarded_client_ip()
    {
        var codes = await RegisterFromAsync(trustedNetworks: "172.16.0.0/12", proxyIp: "172.18.0.1",
            "203.0.113.1", "203.0.113.1", "203.0.113.2");

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.TooManyRequests, HttpStatusCode.OK], codes);
    }

    /// <summary>沒有設定信任的代理：X-Forwarded-For 一律不採用，任何人都不能靠偽造 header 繞過上限。</summary>
    [Fact]
    public async Task Forwarded_header_is_ignored_when_no_proxy_is_trusted()
    {
        var codes = await RegisterFromAsync(trustedNetworks: null, proxyIp: "172.18.0.1",
            "203.0.113.1", "203.0.113.2");

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.TooManyRequests], codes);
    }

    /// <summary>連進來的不是信任的代理（直接連線的玩家自己帶 header）：不採用。</summary>
    [Fact]
    public async Task Forwarded_header_from_untrusted_address_is_ignored()
    {
        var codes = await RegisterFromAsync(trustedNetworks: "172.16.0.0/12", proxyIp: "198.51.100.7",
            "203.0.113.1", "203.0.113.2");

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.TooManyRequests], codes);
    }

    /// <summary>上限設為每個 IP 1 次，依序用不同的 X-Forwarded-For 註冊，回傳各次的狀態碼。</summary>
    private async Task<List<HttpStatusCode>> RegisterFromAsync(string? trustedNetworks, string proxyIp, params string[] forwardedFor)
    {
        using var api = new ApiFactory(db, OkLlm, new Dictionary<string, string?>
        {
            ["Registration:MaxDevicesPerIpPerHour"] = "1",
            ["ReverseProxy:TrustedNetworks"] = trustedNetworks,
        }, remoteIp: proxyIp);
        var client = api.CreateClient();

        var codes = new List<HttpStatusCode>();
        foreach (var ip in forwardedFor)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/Auth/RegisterDevice");
            request.Headers.Add("X-Forwarded-For", ip);
            codes.Add((await client.SendAsync(request)).StatusCode);
        }

        return codes;
    }
}
