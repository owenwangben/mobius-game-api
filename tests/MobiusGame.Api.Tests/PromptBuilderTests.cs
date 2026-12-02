using System.Text.Json;
using MobiusGame.Api.Narrative;

namespace MobiusGame.Api.Tests;

public class PromptBuilderTests
{
    [Fact]
    public void Npc_prompt_uses_profile_and_game_payload_keys()
    {
        var prompt = PromptBuilder.ForNpc(TestData.NpcRq("F_A"));

        Assert.StartsWith("You are 吳警衛, 夜班警衛, a character", prompt.System);
        Assert.Contains("Personality: 謹慎.", prompt.System);

        using var doc = JsonDocument.Parse(prompt.User);
        var root = doc.RootElement;
        Assert.Equal("你昨晚在哪？", root.GetProperty("player_says").GetString());
        var claim = root.GetProperty("allowed_claims")[0];
        Assert.Equal("F_A", claim.GetProperty("fact_id").GetString());
        Assert.Equal("truth", claim.GetProperty("stance").GetString());
        Assert.False(claim.GetProperty("already_said").GetBoolean());
        Assert.Equal(100, root.GetProperty("seconds_remaining").GetInt32());
    }

    [Fact]
    public void Chinese_text_is_not_escaped_in_payload()
    {
        var prompt = PromptBuilder.ForNpc(TestData.NpcRq("F_A"));

        Assert.Contains("你昨晚在哪？", prompt.User);
    }

    [Fact]
    public void Investigate_payload_does_not_expose_fact_ids()
    {
        var prompt = PromptBuilder.ForInvestigate(TestData.InvestigateRq("F_LEDGER_SECRET"));

        Assert.DoesNotContain("F_LEDGER_SECRET", prompt.User);
        using var doc = JsonDocument.Parse(prompt.User);
        Assert.Equal("ledger", doc.RootElement.GetProperty("discovered")[0].GetProperty("id").GetString());
    }

    [Fact]
    public void Player_text_stays_out_of_system_prompt()
    {
        var rq = TestData.NpcRq("F_A");
        var prompt = PromptBuilder.ForNpc(rq);

        Assert.DoesNotContain(rq.PlayerSays, prompt.System);
    }
}
