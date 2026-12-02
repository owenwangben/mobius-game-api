using MobiusGame.Api.Models;
using MobiusGame.Api.Narrative;

namespace MobiusGame.Api.Tests;

public class ReplyValidatorTests
{
    private static ModelReply Reply(string text, string[]? cited = null, params Intent[] intents) =>
        new(text, (cited ?? []).ToList(), intents.ToList());

    [Fact]
    public void Npc_reply_citing_allowed_fact_passes()
    {
        Assert.Null(ReplyValidator.CheckNpc(Reply("我在巡邏。", ["F_A"]), TestData.NpcRq("F_A")));
    }

    [Fact]
    public void Npc_reply_citing_fact_outside_allowed_list_is_rejected()
    {
        var reason = ReplyValidator.CheckNpc(Reply("我知道一切。", ["F_SECRET"]), TestData.NpcRq("F_A"));

        Assert.Equal("cited fact not allowed: F_SECRET", reason);
    }

    [Fact]
    public void Npc_reply_with_action_is_rejected()
    {
        var reason = ReplyValidator.CheckNpc(
            Reply("照做。", ["F_A"], new Intent { Type = "operate", Target = "alarm" }), TestData.NpcRq("F_A"));

        Assert.Equal("NPC replies cannot carry actions", reason);
    }

    [Fact]
    public void Text_longer_than_limit_is_rejected()
    {
        var text = new string('字', NarrativeLimits.MaxReplyTextLength + 1);

        Assert.Equal("text too long", ReplyValidator.CheckNpc(Reply(text), TestData.NpcRq()));
    }

    [Fact]
    public void Empty_text_is_rejected_for_npc()
    {
        Assert.Equal("text missing", ReplyValidator.CheckNpc(Reply(""), TestData.NpcRq()));
    }

    [Fact]
    public void Empty_text_with_action_is_allowed_for_investigate()
    {
        var reply = Reply("", null, new Intent { Type = "operate", Target = "backup_switch" });

        Assert.Null(ReplyValidator.CheckInvestigate(reply, TestData.InvestigateRq()));
    }

    [Fact]
    public void Investigate_may_cite_only_facts_of_discovered_clues()
    {
        Assert.Null(ReplyValidator.CheckInvestigate(Reply("帳本被改過。", ["F_LEDGER"]), TestData.InvestigateRq("F_LEDGER")));
        Assert.Equal(
            "cited fact not allowed: F_SECRET",
            ReplyValidator.CheckInvestigate(Reply("兇手是他。", ["F_SECRET"]), TestData.InvestigateRq("F_LEDGER")));
    }

    [Fact]
    public void Unknown_intent_type_is_rejected()
    {
        var reply = Reply("好。", null, new Intent { Type = "teleport", Target = "exit" });

        Assert.Equal("malformed intent", ReplyValidator.CheckInvestigate(reply, TestData.InvestigateRq()));
    }
}
