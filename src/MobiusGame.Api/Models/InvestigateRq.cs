using System.ComponentModel.DataAnnotations;

namespace MobiusGame.Api.Models;

/// <summary>
/// 自由調查請求：把玩家的話轉成最多一個遊戲動作。欄位對應遊戲 context_builder.gd 的調查封包。
/// </summary>
public sealed class InvestigateRq
{
    /// <summary>玩家說的話（不可信輸入）。</summary>
    [Required, MinLength(1), MaxLength(NarrativeLimits.MaxPlayerSaysLength)]
    public string PlayerSays { get; init; } = "";

    [MaxLength(64)]
    public string Zone { get; init; } = "";

    [MaxLength(NarrativeLimits.MaxListItems)]
    public List<NearbyItem> Nearby { get; init; } = [];

    [MaxLength(NarrativeLimits.MaxListItems)]
    public List<DiscoveredClue> Discovered { get; init; } = [];

    [Range(0, 86400)]
    public int SecondsRemaining { get; init; }
}

public sealed class NearbyItem
{
    [Required, MaxLength(64)]
    public string Id { get; init; } = "";

    [MaxLength(64)]
    public string Label { get; init; } = "";

    public bool Available { get; init; }
}

public sealed class DiscoveredClue
{
    [Required, MaxLength(64)]
    public string Id { get; init; } = "";

    [MaxLength(64)]
    public string Name { get; init; } = "";

    /// <summary>
    /// 這條線索揭露的事實 ID（遊戲端 Clues.facts_of 的結果）。
    /// 伺服器用它檢查 AI 引用的事實；只送給伺服器，不放進提示詞。
    /// </summary>
    [MaxLength(20)]
    public List<string> FactIds { get; init; } = [];
}
