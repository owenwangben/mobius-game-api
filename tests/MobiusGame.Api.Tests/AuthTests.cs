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
}
