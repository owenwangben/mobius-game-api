using MobiusGame.Api.Models;

namespace MobiusGame.Api.Narrative;

/// <summary>
/// 檢查 AI 回覆是否守規則。規則移植自 mobius-game 的 scripts/ai/response_validator.gd，
/// 放在伺服器再檢查一次，因為遊戲端可以被修改。
/// </summary>
public static class ReplyValidator
{
    public static readonly IReadOnlySet<string> IntentTypes =
        new HashSet<string> { "operate", "investigate", "evidence", "hint", "talk", "locate" };

    /// <returns>不合格的原因；合格回傳 null。</returns>
    public static string? CheckNpc(ModelReply reply, NpcTalkRq rq)
    {
        var allowed = rq.AllowedClaims.Select(c => c.FactId).ToHashSet();
        return CheckCommon(reply, allowed, allowEmptyTextWithIntents: false)
            ?? (reply.Intents.Count > 0 ? "NPC replies cannot carry actions" : null);
    }

    /// <returns>不合格的原因；合格回傳 null。</returns>
    public static string? CheckInvestigate(ModelReply reply, InvestigateRq rq)
    {
        var allowed = rq.Discovered.SelectMany(d => d.FactIds).ToHashSet();
        return CheckCommon(reply, allowed, allowEmptyTextWithIntents: true);
    }

    private static string? CheckCommon(ModelReply reply, HashSet<string> allowedFacts, bool allowEmptyTextWithIntents)
    {
        if (reply.Text.Length > NarrativeLimits.MaxReplyTextLength)
        {
            return "text too long";
        }

        // 調查模式下，有動作時可以沒有文字（動作結果本身就會顯示）
        if (reply.Text.Length == 0 && !(allowEmptyTextWithIntents && reply.Intents.Count > 0))
        {
            return "text missing";
        }

        var notAllowed = reply.CitedFacts.FirstOrDefault(f => !allowedFacts.Contains(f));
        if (notAllowed is not null)
        {
            return $"cited fact not allowed: {notAllowed}";
        }

        if (reply.Intents.Any(i => !IntentTypes.Contains(i.Type)))
        {
            return "malformed intent";
        }

        return null;
    }
}
