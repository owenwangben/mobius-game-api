namespace MobiusGame.Api.Upstream;

/// <summary>
/// 上游 AI 服務設定（appsettings 的 Upstream 區段；Docker 用 Upstream__Xxx 環境變數）。
/// 金鑰只放在伺服器，不會回傳給遊戲。
/// </summary>
public sealed class LlmOptions
{
    public const string Section = "Upstream";

    /// <summary>anthropic | openai</summary>
    public string Format { get; set; } = "anthropic";

    public string Url { get; set; } = "";

    public string Key { get; set; } = "";

    public string Model { get; set; } = "";

    public int TimeoutSeconds { get; set; } = 10;

    public int MaxTokens { get; set; } = 400;

    /// <summary>OpenAI 格式時要求 JSON mode（response_format）。</summary>
    public bool JsonMode { get; set; }
}
