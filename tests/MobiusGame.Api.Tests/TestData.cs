using MobiusGame.Api.Models;

namespace MobiusGame.Api.Tests;

internal static class TestData
{
    public static NpcTalkRq NpcRq(params string[] allowedFacts) => new()
    {
        PlayerSays = "你昨晚在哪？",
        Npc = new NpcProfile { Id = "guard", Name = "吳警衛", Role = "夜班警衛", Background = "值夜班十年。", Personality = ["謹慎"] },
        AllowedClaims = allowedFacts
            .Select(f => new AllowedClaim { FactId = f, Stance = "truth", Say = "我在巡邏。" })
            .ToList(),
        SecondsRemaining = 100,
    };

    public static InvestigateRq InvestigateRq(params string[] discoveredFacts) => new()
    {
        PlayerSays = "帳本在哪？",
        Zone = "office",
        Nearby = [new NearbyItem { Id = "ledger", Label = "帳本", Available = true }],
        Discovered = [new DiscoveredClue { Id = "ledger", Name = "帳本", FactIds = discoveredFacts.ToList() }],
        SecondsRemaining = 100,
    };
}
