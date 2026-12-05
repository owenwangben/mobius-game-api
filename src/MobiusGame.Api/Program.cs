using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using MobiusGame.Api.Audit;
using MobiusGame.Api.Auth;
using MobiusGame.Api.Maintenance;
using MobiusGame.Api.Billing;
using MobiusGame.Api.Data;
using MobiusGame.Api.Health;
using MobiusGame.Api.Idempotency;
using MobiusGame.Api.Narrative;
using MobiusGame.Api.ReverseProxy;
using MobiusGame.Api.Upstream;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Default");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException(
        "缺少連線字串 ConnectionStrings:Default（Docker 由環境變數 ConnectionStrings__Default 提供）。");
}

builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<DbMigrator>();

// ---- 上游 AI ----
builder.Services.AddOptions<LlmOptions>()
    .Bind(builder.Configuration.GetSection(LlmOptions.Section))
    .Validate(o => o.Format is "anthropic" or "openai", "Upstream:Format 必須是 anthropic 或 openai")
    .Validate(o => Uri.TryCreate(o.Url, UriKind.Absolute, out _), "Upstream:Url 必須是完整網址")
    .Validate(o => o.Model.Length > 0, "Upstream:Model 不能空白")
    .ValidateOnStart();

// 逾時由 LlmClient 依 Upstream:TimeoutSeconds 控制，這裡關掉 HttpClient 自己的 100 秒預設
builder.Services.AddHttpClient<ILlmClient, LlmClient>(c => c.Timeout = Timeout.InfiniteTimeSpan);

// ---- 額度與計費 ----
builder.Services.AddOptions<QuotaOptions>()
    .Bind(builder.Configuration.GetSection(QuotaOptions.Section))
    .Validate(o => o.DeviceDailyCalls >= 0 && o.BudgetDailyUsd >= 0, "Quota 設定不能是負數")
    .ValidateOnStart();
builder.Services.AddOptions<PricingOptions>()
    .Bind(builder.Configuration.GetSection(PricingOptions.Section))
    .Validate(o => o.InputUsdPerMillionTokens >= 0 && o.OutputUsdPerMillionTokens >= 0, "Pricing 設定不能是負數")
    .ValidateOnStart();
builder.Services.AddSingleton<QuotaService>();

// ---- 裝置身分 ----
builder.Services.AddOptions<RegistrationOptions>()
    .Bind(builder.Configuration.GetSection(RegistrationOptions.Section))
    .Validate(o => o.IpHashSalt.Length >= 16, "Registration:IpHashSalt 至少 16 個字元（Docker 由 .env 的 IP_HASH_SALT 提供）")
    .Validate(o => o.MaxDevicesPerIpPerHour > 0, "Registration:MaxDevicesPerIpPerHour 必須大於 0")
    .ValidateOnStart();
builder.Services.AddSingleton<DeviceService>();
builder.Services.AddAuthentication(DeviceTokenAuthenticationHandler.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, DeviceTokenAuthenticationHandler>(DeviceTokenAuthenticationHandler.SchemeName, null);
builder.Services.AddAuthorization();

builder.Services.AddSingleton<IdempotencyStore>();

// ---- 熔斷、稽核、背景清理 ----
builder.Services.AddOptions<CircuitBreakerOptions>()
    .Bind(builder.Configuration.GetSection(CircuitBreakerOptions.Section))
    .Validate(o => o.FailureThreshold > 0 && o.BreakSeconds > 0, "CircuitBreaker 設定必須大於 0")
    .ValidateOnStart();
builder.Services.AddSingleton<CircuitBreaker>();
builder.Services.AddSingleton<RequestLogStore>();
builder.Services.AddOptions<MaintenanceOptions>()
    .Bind(builder.Configuration.GetSection(MaintenanceOptions.Section))
    .Validate(o => o.ReservationTimeoutSeconds > 0 && o.IdempotencyRetentionHours > 0, "Maintenance 設定必須大於 0")
    // 圈存時限要比上游逾時多留 30 秒（資料庫操作、排程延遲）：正常進行中的請求，圈存不能先被背景清理退回，
    // 否則結算時只能補記，全站預算可能被超過
    .Validate<IOptions<LlmOptions>>(
        (o, llm) => o.ReservationTimeoutSeconds >= llm.Value.TimeoutSeconds + 30,
        "Maintenance:ReservationTimeoutSeconds 必須至少比 Upstream:TimeoutSeconds 多 30 秒")
    .ValidateOnStart();
builder.Services.AddSingleton<MaintenanceService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<MaintenanceService>());

builder.Services.AddScoped<NarrativeService>();

// 明確指定 JSON 編碼器：回應與冪等紀錄共用同一份設定，重送時內容才會一字不差。
// 中文保留原字不轉 \uXXXX；回應只給遊戲讀取，不會嵌進 HTML。
builder.Services.AddControllers()
    .AddJsonOptions(o => o.JsonSerializerOptions.Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping);
builder.Services.AddProblemDetails();

builder.Services.AddHealthChecks()
    .AddCheck<PostgresHealthCheck>("postgres")
    .AddCheck<UpstreamCircuitHealthCheck>("upstream-circuit");

var app = builder.Build();

// 啟動時套用資料庫 migration（多個執行個體同時啟動也安全，見 DbMigrator）
await app.Services.GetRequiredService<DbMigrator>().MigrateAsync();

// 放在反向代理後面時取得玩家的真實 IP（沒設定 ReverseProxy:TrustedNetworks 就不啟用）
app.UseTrustedForwardedHeaders();

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

// 基礎設施端點，不放在 api/ 底下（見規劃文件 4.0）
app.MapHealthChecks("/health");

app.Run();

// 讓整合測試（WebApplicationFactory）可以參照
public partial class Program;
