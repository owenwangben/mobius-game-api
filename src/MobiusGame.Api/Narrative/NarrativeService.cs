using Microsoft.Extensions.Options;
using MobiusGame.Api.Audit;
using MobiusGame.Api.Billing;
using MobiusGame.Api.Models;
using MobiusGame.Api.Upstream;

namespace MobiusGame.Api.Narrative;

/// <summary>
/// 一次對話的流程：熔斷檢查 → 圈存額度 → 呼叫 AI → 解析、驗證 → 結算 → 寫稽核 log。
/// 任何一步失敗都回傳失敗原因，由 Controller 轉成對應的狀態碼；遊戲收到非 200 會自動改用離線對話。
/// </summary>
public sealed class NarrativeService(
    ILlmClient llm,
    QuotaService quota,
    CircuitBreaker breaker,
    RequestLogStore audit,
    IOptions<LlmOptions> llmOptions,
    TimeProvider clock,
    ILogger<NarrativeService> logger)
{
    public Task<NarrativeResult<NpcTalkRs>> NpcTalkAsync(string deviceId, NpcTalkRq rq, CancellationToken ct) =>
        RunAsync(
            NewLog(deviceId, "NpcTalk", rq.Npc.Id, rq.PlayerSays),
            PromptBuilder.ForNpc(rq),
            reply => ReplyValidator.CheckNpc(reply, rq),
            (reply, remaining) => new NpcTalkRs
            {
                Text = reply.Text,
                CitedFacts = reply.CitedFacts,
                Quota = new QuotaInfo { RemainingToday = remaining },
            },
            ct);

    public Task<NarrativeResult<InvestigateRs>> InvestigateAsync(string deviceId, InvestigateRq rq, CancellationToken ct) =>
        RunAsync(
            NewLog(deviceId, "Investigate", null, rq.PlayerSays),
            PromptBuilder.ForInvestigate(rq),
            reply => ReplyValidator.CheckInvestigate(reply, rq),
            (reply, remaining) => new InvestigateRs
            {
                Text = reply.Text,
                CitedFacts = reply.CitedFacts,
                Intents = reply.Intents,
                Quota = new QuotaInfo { RemainingToday = remaining },
            },
            ct);

    private RequestLogEntry NewLog(string deviceId, string endpoint, string? npcId, string playerSays) => new()
    {
        CreatedAt = clock.GetUtcNow(),
        DeviceId = deviceId,
        Endpoint = endpoint,
        NpcId = npcId,
        PlayerSaysLength = playerSays.Length,
    };

    private async Task<NarrativeResult<T>> RunAsync<T>(
        RequestLogEntry log,
        Prompt prompt,
        Func<ModelReply, string?> validate,
        Func<ModelReply, int, T> toResponse,
        CancellationToken ct)
        where T : class
    {
        var started = clock.GetTimestamp();
        try
        {
            return await ExecuteAsync(log, prompt, validate, toResponse, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            log.Result = RequestResult.Cancelled;
            throw;
        }
        catch (Exception ex)
        {
            log.Result = RequestResult.Error;
            log.Reason = ex.GetType().Name;
            throw;
        }
        finally
        {
            log.LatencyMs = (int)clock.GetElapsedTime(started).TotalMilliseconds;
            await audit.WriteAsync(log);
        }
    }

    private async Task<NarrativeResult<T>> ExecuteAsync<T>(
        RequestLogEntry log,
        Prompt prompt,
        Func<ModelReply, string?> validate,
        Func<ModelReply, int, T> toResponse,
        CancellationToken ct)
        where T : class
    {
        // 1. 熔斷：上游一直失敗時直接拒絕，不圈存、不等逾時
        if (!breaker.TryAcquire(out var retryAfter))
        {
            log.Result = RequestResult.CircuitOpen;
            return NarrativeResult<T>.Fail(NarrativeError.CircuitOpen, "upstream circuit is open", retryAfter);
        }

        var breakerResolved = false;
        try
        {
            // 2. 圈存。輸入 token 數在呼叫前無法精確得知，用「字元數」當上限估計
            var maxTokens = llmOptions.Value.MaxTokens;
            var estimatedInput = prompt.System.Length + prompt.User.Length;
            var reserve = await quota.ReserveAsync(log.DeviceId, quota.Pricing.Cost(estimatedInput, maxTokens), ct);
            if (reserve.Reservation is not { } reservation)
            {
                var quotaExceeded = reserve.Failure == ReserveFailure.DeviceQuotaExceeded;
                log.Result = quotaExceeded ? RequestResult.QuotaExceeded : RequestResult.BudgetExceeded;
                return NarrativeResult<T>.Fail(
                    quotaExceeded ? NarrativeError.DeviceQuotaExceeded : NarrativeError.BudgetExceeded, log.Result);
            }

            var settled = false;
            try
            {
                // 3. 呼叫 AI。不傳入請求的取消訊號：玩家中途斷線時，上游可能已經開始產生內容、開始計費，
                //    中斷呼叫只會讓這筆費用沒記到帳。所以照樣等它完成（仍受 Upstream:TimeoutSeconds 限制），
                //    照實結算，回應寫進冪等紀錄；玩家用同一個 key 重送時直接拿到結果，不會再付一次錢。
                LlmCompletion completion;
                try
                {
                    completion = await llm.CompleteAsync(prompt, CancellationToken.None);
                }
                catch (UpstreamException ex)
                {
                    breaker.RecordFailure();
                    breakerResolved = true;
                    await quota.ReleaseAsync(reservation);
                    settled = true;
                    logger.LogWarning("{Endpoint} upstream failed: {Reason}", log.Endpoint, ex.Reason);
                    log.Result = RequestResult.UpstreamError;
                    log.Reason = ex.Reason;
                    return NarrativeResult<T>.Fail(NarrativeError.Upstream, ex.Reason);
                }

                breaker.RecordSuccess();
                breakerResolved = true;

                // 上游沒回報用量時，用圈存時的估計值計費（寧可多算）
                log.InputTokens = completion.InputTokens;
                log.OutputTokens = completion.OutputTokens;
                var cost = quota.Pricing.Cost(completion.InputTokens ?? estimatedInput, completion.OutputTokens ?? maxTokens);
                log.CostUsd = cost;

                // 4. 解析、驗證
                var error = ReplyParser.TryParse(completion.Text, out var reply, out var parseError)
                    ? validate(reply)
                    : parseError;

                if (error is not null)
                {
                    await quota.SettleCostOnlyAsync(reservation, cost);
                    settled = true;
                    logger.LogWarning("{Endpoint} rejected: {Reason}", log.Endpoint, error);
                    log.Result = RequestResult.Rejected;
                    log.Reason = error;
                    return NarrativeResult<T>.Fail(NarrativeError.Rejected, error);
                }

                // 5. 結算
                var remaining = await quota.SettleAsync(reservation, cost);
                settled = true;
                log.Result = RequestResult.Ok;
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
        finally
        {
            // 放行了但上游沒有給出結果（額度不足、請求取消）：歸還熔斷器的試探名額
            if (!breakerResolved)
            {
                breaker.Release();
            }
        }
    }
}

public enum NarrativeError
{
    DeviceQuotaExceeded,
    BudgetExceeded,
    CircuitOpen,
    Upstream,
    Rejected,
}

public sealed class NarrativeResult<T> where T : class
{
    public T? Value { get; private init; }

    public NarrativeError? ErrorKind { get; private init; }

    public string? Error { get; private init; }

    /// <summary>建議客戶端多久後再試（熔斷時使用）。</summary>
    public TimeSpan? RetryAfter { get; private init; }

    public static NarrativeResult<T> Ok(T value) => new() { Value = value };

    public static NarrativeResult<T> Fail(NarrativeError kind, string error, TimeSpan? retryAfter = null) =>
        new() { ErrorKind = kind, Error = error, RetryAfter = retryAfter };
}
