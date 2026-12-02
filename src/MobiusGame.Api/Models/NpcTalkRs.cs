namespace MobiusGame.Api.Models;

/// <summary>
/// NPC 對話回應。NPC 回覆不能帶遊戲動作，所以沒有 intents。
/// </summary>
public sealed class NpcTalkRs
{
    public string Text { get; init; } = "";

    public List<string> CitedFacts { get; init; } = [];

    public QuotaInfo Quota { get; init; } = new();
}

public sealed class QuotaInfo
{
    /// <summary>這台裝置今天（UTC）還能呼叫幾次。</summary>
    public int RemainingToday { get; init; }
}
