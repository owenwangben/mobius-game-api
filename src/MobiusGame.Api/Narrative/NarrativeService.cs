using MobiusGame.Api.Models;
using MobiusGame.Api.Upstream;

namespace MobiusGame.Api.Narrative;

/// <summary>
/// 一次對話的流程：組提示詞 → 呼叫 AI → 解析 → 驗證。
/// 任何一步失敗都回傳失敗原因，由 Controller 轉成 502；遊戲收到非 200 會自動改用離線對話。
/// </summary>
public sealed class NarrativeService(ILlmClient llm, ILogger<NarrativeService> logger)
{
    public async Task<NarrativeResult<NpcTalkRs>> NpcTalkAsync(NpcTalkRq rq, CancellationToken ct)
    {
        var (reply, error) = await AskAsync(PromptBuilder.ForNpc(rq), ct);
        error ??= ReplyValidator.CheckNpc(reply!, rq);
        if (error is not null)
        {
            logger.LogWarning("NpcTalk rejected (npc={Npc}): {Reason}", rq.Npc.Id, error);
            return NarrativeResult<NpcTalkRs>.Fail(error);
        }

        return NarrativeResult<NpcTalkRs>.Ok(new NpcTalkRs { Text = reply!.Text, CitedFacts = reply.CitedFacts });
    }

    public async Task<NarrativeResult<InvestigateRs>> InvestigateAsync(InvestigateRq rq, CancellationToken ct)
    {
        var (reply, error) = await AskAsync(PromptBuilder.ForInvestigate(rq), ct);
        error ??= ReplyValidator.CheckInvestigate(reply!, rq);
        if (error is not null)
        {
            logger.LogWarning("Investigate rejected: {Reason}", error);
            return NarrativeResult<InvestigateRs>.Fail(error);
        }

        return NarrativeResult<InvestigateRs>.Ok(new InvestigateRs
        {
            Text = reply!.Text,
            CitedFacts = reply.CitedFacts,
            Intents = reply.Intents,
        });
    }

    private async Task<(ModelReply? Reply, string? Error)> AskAsync(Prompt prompt, CancellationToken ct)
    {
        string raw;
        try
        {
            raw = await llm.CompleteAsync(prompt, ct);
        }
        catch (UpstreamException ex)
        {
            return (null, ex.Reason);
        }

        return ReplyParser.TryParse(raw, out var reply, out var parseError)
            ? (reply, null)
            : (null, parseError);
    }
}

public sealed class NarrativeResult<T> where T : class
{
    public T? Value { get; private init; }

    public string? Error { get; private init; }

    public static NarrativeResult<T> Ok(T value) => new() { Value = value };

    public static NarrativeResult<T> Fail(string error) => new() { Error = error };
}
