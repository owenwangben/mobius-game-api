using Microsoft.AspNetCore.Mvc;
using MobiusGame.Api.Models;
using MobiusGame.Api.Narrative;

namespace MobiusGame.Api.Controllers;

/// <summary>
/// 遊戲的 AI 對話入口。路由規則比照 SinoPac.Cards.Api：api/[controller]/[action]，一律 POST。
/// </summary>
[ApiController]
[Route("api/[controller]/[action]")]
public sealed class NarrativeController(NarrativeService narrative) : ControllerBase
{
    /// <summary>跟 NPC 對話。</summary>
    [HttpPost]
    [RequestSizeLimit(NarrativeLimits.MaxRequestBodyBytes)]
    [ProducesResponseType<NpcTalkRs>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public async Task<ActionResult<NpcTalkRs>> NpcTalk(NpcTalkRq rq, CancellationToken ct)
    {
        var result = await narrative.NpcTalkAsync(rq, ct);
        return result.Value is not null ? result.Value : BadGateway(result.Error!);
    }

    /// <summary>自由調查：把玩家的話轉成最多一個遊戲動作。</summary>
    [HttpPost]
    [RequestSizeLimit(NarrativeLimits.MaxRequestBodyBytes)]
    [ProducesResponseType<InvestigateRs>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public async Task<ActionResult<InvestigateRs>> Investigate(InvestigateRq rq, CancellationToken ct)
    {
        var result = await narrative.InvestigateAsync(rq, ct);
        return result.Value is not null ? result.Value : BadGateway(result.Error!);
    }

    private ObjectResult BadGateway(string reason) =>
        Problem(statusCode: StatusCodes.Status502BadGateway, title: "AI reply rejected", detail: reason);
}
