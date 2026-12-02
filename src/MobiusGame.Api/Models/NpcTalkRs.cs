namespace MobiusGame.Api.Models;

/// <summary>
/// NPC 對話回應。NPC 回覆不能帶遊戲動作，所以沒有 intents。
/// </summary>
public sealed class NpcTalkRs
{
    public string Text { get; init; } = "";

    public List<string> CitedFacts { get; init; } = [];
}
