namespace MobiusGame.Api.Models;

public sealed class InvestigateRs
{
    public string Text { get; init; } = "";

    public List<string> CitedFacts { get; init; } = [];

    /// <summary>AI 提議的遊戲動作。遊戲端仍會自己檢查距離與條件。</summary>
    public List<Intent> Intents { get; init; } = [];

    public QuotaInfo Quota { get; init; } = new();
}

public sealed class Intent
{
    public string Type { get; init; } = "";

    public string Target { get; init; } = "";
}
