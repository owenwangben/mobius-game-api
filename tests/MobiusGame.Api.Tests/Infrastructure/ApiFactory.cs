using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using MobiusGame.Api.Models;
using MobiusGame.Api.Upstream;

namespace MobiusGame.Api.Tests.Infrastructure;

/// <summary>
/// 建立接到測試資料庫的 API。每個實例用不同的「今天」，
/// 讓每日額度、全站預算這些以日期為鍵的資料彼此隔離，測試互不干擾。
/// </summary>
public sealed class ApiFactory : IDisposable
{
    private static int _dayOffset;

    private readonly WebApplicationFactory<Program> _factory;

    /// <param name="remoteIp">
    /// TestServer 預設沒有連線來源 IP；給了就當作「直接連進來的那一方」（例如反向代理）的位址。
    /// </param>
    public ApiFactory(PostgresFixture db, ILlmClient llm, IDictionary<string, string?>? settings = null, string? remoteIp = null)
    {
        Today = new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero).AddDays(Interlocked.Increment(ref _dayOffset));
        var clock = Clock = new ManualTimeProvider(Today);

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:Default", db.ConnectionString);
            b.UseSetting("Registration:IpHashSalt", "integration-test-salt");
            b.UseSetting("Registration:MaxDevicesPerIpPerHour", "1000");
            // 背景清理不自動跑：測試直接呼叫 MaintenanceService.RunOnceAsync，結果才可預期
            b.UseSetting("Maintenance:IntervalSeconds", "0");
            foreach (var (k, v) in settings ?? new Dictionary<string, string?>())
            {
                b.UseSetting(k, v);
            }

            b.ConfigureTestServices(s =>
            {
                s.AddSingleton(llm);
                s.AddSingleton<TimeProvider>(clock);
                if (remoteIp is not null)
                {
                    s.AddSingleton<IStartupFilter>(new RemoteIpStartupFilter(IPAddress.Parse(remoteIp)));
                }
            });
        });
    }

    public DateTimeOffset Today { get; }

    public DateOnly TodayDate => DateOnly.FromDateTime(Today.UtcDateTime);

    /// <summary>API 看到的「現在」；可以往前調，用來測逾時。</summary>
    public ManualTimeProvider Clock { get; }

    public IServiceProvider Services => _factory.Services;

    public HttpClient CreateClient() => _factory.CreateClient();

    /// <summary>註冊一台新裝置，回傳已帶好 token 的 client。</summary>
    public async Task<(HttpClient Client, string DeviceId)> CreateDeviceClientAsync()
    {
        var client = _factory.CreateClient();
        var res = await client.PostAsync("/api/Auth/RegisterDevice", null);
        res.EnsureSuccessStatusCode();
        var rs = (await res.Content.ReadFromJsonAsync<RegisterDeviceRs>())!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", rs.Token);
        return (client, rs.DeviceId);
    }

    public void Dispose() => _factory.Dispose();
}

/// <summary>在整條 pipeline 最前面設定連線來源 IP，模擬請求經過反向代理進來。</summary>
internal sealed class RemoteIpStartupFilter(IPAddress remoteIp) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use((ctx, nextMiddleware) =>
        {
            ctx.Connection.RemoteIpAddress = remoteIp;
            return nextMiddleware(ctx);
        });
        next(app);
    };
}

/// <summary>手動控制的時鐘。只影響 GetUtcNow（日期、逾時判斷）；耗時計算仍用真的時間。</summary>
public sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private long _offsetTicks;

    public override DateTimeOffset GetUtcNow() => start.AddTicks(Interlocked.Read(ref _offsetTicks));

    public void Advance(TimeSpan by) => Interlocked.Add(ref _offsetTicks, by.Ticks);
}

public static class HttpClientExtensions
{
    /// <summary>送出帶 Idempotency-Key 的 POST；key 不給就產生新的。</summary>
    public static Task<HttpResponseMessage> PostIdempotentAsync<T>(
        this HttpClient client, string url, T body, string? key = null, CancellationToken ct = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString());
        return client.SendAsync(request, ct);
    }
}
