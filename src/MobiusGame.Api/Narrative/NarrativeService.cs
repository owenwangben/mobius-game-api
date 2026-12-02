using Microsoft.Extensions.Options;
using MobiusGame.Api.Billing;
using MobiusGame.Api.Models;
using MobiusGame.Api.Upstream;

namespace MobiusGame.Api.Narrative;

/// <summary>
/// 一次對話的流程：組提示詞 → 圈存額度 → 呼叫 AI → 解析、驗證 → 結算。
/// 任何一步失敗都回傳失敗原因，由 Controller 轉成對應的狀態碼；遊戲收到非 200 會自動改用離線對話。
/// </summary>
public sealed class NarrativeService(
    ILlmClient llm,
    QuotaService quota,
    IOptions<LlmOptions> llmOptions,
    ILogger<NarrativeService> logger)
{
    public Task<NarrativeResult<NpcTalkRs>> NpcTalkAsync(string deviceId, NpcTalkRq rq, CancellationToken ct) =>
        RunAsync(
            deviceId,
            PromptBuilder.ForNpc(rq),
            reply => ReplyValidator.CheckNpc(reply, rq),
            (reply, remaining) => new NpcTalkRs
            {
                Text = reply.Text,
                CitedFacts = reply.CitedFacts,
                Quota = new QuotaInfo { RemainingToday = remaining },
            },
            $"NpcTalk(npc={rq.Npc.Id})",
            ct);

    public Task<NarrativeResult<InvestigateRs>> InvestigateAsync(string deviceId, InvestigateRq rq, CancellationToken ct) =>
        RunAsync(
            deviceId,
            PromptBuilder.ForInvestigate(rq),
            reply => ReplyValidator.CheckInvestigate(reply, rq),
            (reply, remaining) => new InvestigateRs
            {
                Text = reply.Text,
                CitedFacts = reply.CitedFacts,
                Intents = reply.Intents,
                Quota = new QuotaInfo { RemainingToday = remaining },
            },
            "Investigate",
            ct);

    private async Task<NarrativeResult<T>> RunAsync<T>(
        string deviceId,
        Prompt prompt,
        Func<ModelReply, string?> validate,
        Func<ModelReply, int, T> toResponse,
        string label,
        CancellationToken ct)
        where T : class
    {
        var maxTokens = llmOptions.Value.MaxTokens;

        // 輸入 token 數在呼叫前無法精確得知，用「字元數」當上限估計（中英文一個字元通常不超過一個 token）
        var estimatedInput = prompt.System.Length + prompt.User.Length;
        var reserve = await quota.ReserveAsync(deviceId, quota.Pricing.Cost(estimatedInput, maxTokens), ct);
        if (reserve.Reservation is not { } reservation)
        {
            var kind = reserve.Failure == ReserveFailure.DeviceQuotaExceeded
                ? NarrativeError.DeviceQuotaExceeded
                : NarrativeError.BudgetExceeded;
            logger.LogInformation("{Label} refused for {Device}: {Kind}", label, deviceId, kind);
            return NarrativeResult<T>.Fail(kind, kind.ToString());
        }

        var settled = false;
        try
        {
            LlmCompletion completion;
            try
            {
                completion = await llm.CompleteAsync(prompt, ct);
            }
            catch (UpstreamException ex)
            {
                await quota.ReleaseAsync(reservation);
                settled = true;
                logger.LogWarning("{Label} upstream failed: {Reason}", label, ex.Reason);
                return NarrativeResult<T>.Fail(NarrativeError.Upstream, ex.Reason);
            }

            // 上游沒回報用量時，用圈存時的估計值計費（寧可多算）
            var cost = quota.Pricing.Cost(
                completion.InputTokens ?? estimatedInput,
                completion.OutputTokens ?? maxTokens);

            var error = ReplyParser.TryParse(completion.Text, out var reply, out var parseError)
                ? validate(reply)
                : parseError;

            if (error is not null)
            {
                await quota.SettleCostOnlyAsync(reservation, cost);
                settled = true;
                logger.LogWarning("{Label} rejected: {Reason}", label, error);
                return NarrativeResult<T>.Fail(NarrativeError.Rejected, error);
            }

            var remaining = await quota.SettleAsync(reservation, cost);
            settled = true;
            return NarrativeResult<T>.Ok(toResponse(reply!, remaining));
        }
        finally
        {
            // 請求被取消或發生未預期的例外：一定要解圈，否則額度會一直卡在 reserved
            if (!settled)
            {
                await quota.ReleaseAsync(reservation);
            }
        }
    }
}

public enum NarrativeError
{
    DeviceQuotaExceeded,
    BudgetExceeded,
    Upstream,
    Rejected,
}

public sealed class NarrativeResult<T> where T : class
{
    public T? Value { get; private init; }

    public NarrativeError? ErrorKind { get; private init; }

    public string? Error { get; private init; }

    public static NarrativeResult<T> Ok(T value) => new() { Value = value };

    public static NarrativeResult<T> Fail(NarrativeError kind, string error) => new() { ErrorKind = kind, Error = error };
}
