using System.ComponentModel.DataAnnotations;

namespace MobiusGame.Api.Models;

/// <summary>
/// NPC 對話請求。欄位對應遊戲 context_builder.gd 組出的 NPC 封包。
/// </summary>
public sealed class NpcTalkRq
{
    /// <summary>玩家說的話（不可信輸入）。</summary>
    [Required, MinLength(1), MaxLength(NarrativeLimits.MaxPlayerSaysLength)]
    public string PlayerSays { get; init; } = "";

    [Required]
    public NpcProfile Npc { get; init; } = new();

    /// <summary>這個 NPC 此刻可以說的事實。AI 只能引用這裡列出的 factId。</summary>
    [Required, MaxLength(NarrativeLimits.MaxAllowedClaims)]
    public List<AllowedClaim> AllowedClaims { get; init; } = [];

    [Range(0, 86400)]
    public int SecondsRemaining { get; init; }
}

public sealed class NpcProfile
{
    [Required, MaxLength(32)]
    public string Id { get; init; } = "";

    [Required, MaxLength(64)]
    public string Name { get; init; } = "";

    [MaxLength(64)]
    public string Role { get; init; } = "";

    [MaxLength(500)]
    public string Background { get; init; } = "";

    [MaxLength(10)]
    public List<string> Personality { get; init; } = [];
}

public sealed class AllowedClaim
{
    [Required, MaxLength(64)]
    public string FactId { get; init; } = "";

    /// <summary>truth：可以說；lie：堅稱這個說法；withhold：拒絕談。</summary>
    [Required, AllowedValues("truth", "lie", "withhold")]
    public string Stance { get; init; } = "";

    [Required, MaxLength(300)]
    public string Say { get; init; } = "";

    public bool AlreadySaid { get; init; }
}
