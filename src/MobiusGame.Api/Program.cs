using MobiusGame.Api.Health;
using MobiusGame.Api.Narrative;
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

builder.Services.AddOptions<LlmOptions>()
    .Bind(builder.Configuration.GetSection(LlmOptions.Section))
    .Validate(o => o.Format is "anthropic" or "openai", "Upstream:Format 必須是 anthropic 或 openai")
    .Validate(o => Uri.TryCreate(o.Url, UriKind.Absolute, out _), "Upstream:Url 必須是完整網址")
    .Validate(o => o.Model.Length > 0, "Upstream:Model 不能空白")
    .ValidateOnStart();

// 逾時由 LlmClient 依 Upstream:TimeoutSeconds 控制，這裡關掉 HttpClient 自己的 100 秒預設
builder.Services.AddHttpClient<ILlmClient, LlmClient>(c => c.Timeout = Timeout.InfiniteTimeSpan);
builder.Services.AddScoped<NarrativeService>();

builder.Services.AddControllers();
builder.Services.AddProblemDetails();

builder.Services.AddHealthChecks()
    .AddCheck<PostgresHealthCheck>("postgres");

var app = builder.Build();

app.MapControllers();

// 基礎設施端點，不放在 api/ 底下（見規劃文件 4.0）
app.MapHealthChecks("/health");

app.Run();

// 讓整合測試（WebApplicationFactory）可以參照
public partial class Program;
