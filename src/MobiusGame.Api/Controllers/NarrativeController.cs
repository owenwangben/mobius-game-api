using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MobiusGame.Api.Auth;
using MobiusGame.Api.Idempotency;
using MobiusGame.Api.Models;
using MobiusGame.Api.Narrative;

namespace MobiusGame.Api.Controllers;

/// <summary>
/// 遊戲的 AI 對話入口。路由規則比照 SinoPac.Cards.Api：api/[controller]/[action]，一律 POST。
/// 需要裝置 token（Authorization: Bearer mbx_...）與 Idempotency-Key header。
/// </summary>
[ApiController]
[Authorize]
[Route("api/[controller]/[action]")]
[ProducesResponseType(StatusCodes.Status400BadRequest)]
[ProducesResponseType(StatusCodes.Status401Unauthorized)]
[ProducesResponseType(StatusCodes.Status409Conflict)]
[ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
[ProducesResponseType(StatusCodes.Status429TooManyRequests)]
[ProducesResponseType(StatusCodes.Status502BadGateway)]
[ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
public sealed class NarrativeController(NarrativeService narrative, TimeProvider clock) : ControllerBase
{
    /// <summary>跟 NPC 對話。</summary>
    [HttpPost]
    [Idempotent]
    [RequestSizeLimit(NarrativeLimits.MaxRequestBodyBytes)]
    [ProducesResponseType<NpcTalkRs>(StatusCodes.Status200OK)]
    public async Task<ActionResult<NpcTalkRs>> NpcTalk(NpcTalkRq rq, CancellationToken ct)
    {
        var result = await narrative.NpcTalkAsync(User.DeviceId(), rq, ct);
        return result.Value is not null ? result.Value : Failure(result);
    }

    /// <summary>自由調查：把玩家的話轉成最多一個遊戲動作。</summary>
    [HttpPost]
    [Idempotent]
    [RequestSizeLimit(NarrativeLimits.MaxRequestBodyBytes)]
    [ProducesResponseType<InvestigateRs>(StatusCodes.Status200OK)]
    public async Task<ActionResult<InvestigateRs>> Investigate(InvestigateRq rq, CancellationToken ct)
    {
        var result = await narrative.InvestigateAsync(User.DeviceId(), rq, ct);
        return result.Value is not null ? result.Value : Failure(result);
    }

    private ObjectResult Failure<T>(NarrativeResult<T> result) where T : class
    {
        switch (result.ErrorKind!.Value)
        {
            case NarrativeError.CircuitOpen:
                Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(result.RetryAfter!.Value.TotalSeconds)).ToString();
                return Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "AI temporarily unavailable",
                    detail: "upstream circuit is open");
            case NarrativeError.DeviceQuotaExceeded:
                // 額度以 UTC 日期計算，下一個 UTC 午夜重置
                var now = clock.GetUtcNow();
                var reset = new DateTimeOffset(now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero);
                Response.Headers.RetryAfter = ((int)Math.Ceiling((reset - now).TotalSeconds)).ToString();
                return Problem(statusCode: StatusCodes.Status429TooManyRequests, title: "Daily quota exceeded",
                    detail: "this device has used today's quota");
            case NarrativeError.BudgetExceeded:
                return Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Service budget exceeded",
                    detail: "today's AI budget is used up");
            default:
                return Problem(statusCode: StatusCodes.Status502BadGateway, title: "AI reply rejected", detail: result.Error);
        }
    }
}
