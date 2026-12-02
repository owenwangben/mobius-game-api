// 假的 AI 服務：回傳固定答案，開發與 CI 用，不需要金鑰、不花錢。
// 支援 Anthropic（POST /v1/messages）與 OpenAI（POST /v1/chat/completions）兩種格式。
//
// 情境（scenario）選擇方式，優先順序由高到低：
//   1. 玩家輸入裡寫 [fake:情境]，例如 "你在哪？[fake:badfact]"
//   2. 環境變數 FAKE_SCENARIO
//   3. 預設 ok
// 情境：ok、fenced、badfact、badintent、garbage、err500、slow
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

var defaultScenario = Environment.GetEnvironmentVariable("FAKE_SCENARIO") ?? "ok";

app.MapGet("/", () => "fake-llm is running");

app.MapPost("/v1/messages", async (JsonNode body) =>
{
    var user = body["messages"]?[0]?["content"]?.GetValue<string>() ?? "{}";
    return await Answer(user, text => new JsonObject
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        ["usage"] = new JsonObject { ["input_tokens"] = 120, ["output_tokens"] = 40 },
    });
});

app.MapPost("/v1/chat/completions", async (JsonNode body) =>
{
    var user = body["messages"]?.AsArray()
        .FirstOrDefault(m => m?["role"]?.GetValue<string>() == "user")?["content"]?.GetValue<string>() ?? "{}";
    return await Answer(user, text => new JsonObject
    {
        ["choices"] = new JsonArray(new JsonObject
        {
            ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = text },
        }),
        ["usage"] = new JsonObject { ["prompt_tokens"] = 120, ["completion_tokens"] = 40 },
    });
});

app.Run();

async Task<IResult> Answer(string userContent, Func<string, JsonObject> wrap)
{
    JsonNode payload;
    try
    {
        payload = JsonNode.Parse(userContent) ?? new JsonObject();
    }
    catch (JsonException)
    {
        payload = new JsonObject();
    }

    var playerSays = payload["player_says"]?.GetValue<string>() ?? "";
    var marker = Regex.Match(playerSays, @"\[fake:(\w+)\]");
    var scenario = marker.Success ? marker.Groups[1].Value : defaultScenario;

    switch (scenario)
    {
        case "err500":
            return Results.Text("boom", statusCode: 500);
        case "slow":
            await Task.Delay(TimeSpan.FromSeconds(15));
            break;
        case "garbage":
            return Results.Json(wrap("I am sorry, as a language model I cannot help with that."));
    }

    var claims = payload["allowed_claims"]?.AsArray() ?? [];
    var firstFact = claims.Count > 0 ? claims[0]?["fact_id"]?.GetValue<string>() : null;

    JsonObject reply = scenario switch
    {
        "badfact" => Reply("我什麼都知道。", ["F_NOT_ALLOWED"], []),
        "badintent" => Reply("照做吧。", firstFact is null ? [] : [firstFact], [Intent("operate", "alarm")]),
        _ when claims.Count > 0 => Reply("[fake] " + claims[0]?["say"]?.GetValue<string>(), [firstFact!], []),
        _ when playerSays.Contains("在哪") && playerSays.Contains("帳本") => Reply("[fake] 我幫你找帳本的位置。", [], [Intent("locate", "ledger")]),
        _ when playerSays.Contains("備援") => Reply("", [], [Intent("operate", "backup_switch")]),
        _ => Reply("[fake] 你可以讀帳本、查看監視器，或試著打開置物櫃。", [], []),
    };

    var json = reply.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    var text = scenario == "fenced" ? "好的！\n```json\n" + json + "\n```" : json;
    return Results.Json(wrap(text));
}

static JsonObject Reply(string text, string[] cited, JsonObject[] intents) => new()
{
    ["text"] = text,
    ["cited_facts"] = new JsonArray(cited.Select(c => (JsonNode)JsonValue.Create(c)!).ToArray()),
    ["intents"] = new JsonArray(intents.Cast<JsonNode>().ToArray()),
};

static JsonObject Intent(string type, string target) => new() { ["type"] = type, ["target"] = target };
