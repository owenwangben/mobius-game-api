using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using MobiusGame.Api.Auth;
using MobiusGame.Api.Models;

namespace MobiusGame.Api.Controllers;

[ApiController]
[Route("api/[controller]/[action]")]
public sealed class AuthController(DeviceService devices) : ControllerBase
{
    /// <summary>註冊裝置、取得 token。遊戲第一次啟動時呼叫一次，token 存在遊戲的 user:// 資料夾。</summary>
    [HttpPost]
    [AllowAnonymous]
    [ProducesResponseType<RegisterDeviceRs>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<RegisterDeviceRs>> RegisterDevice(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RegisterDeviceRq? rq, CancellationToken ct)
    {
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
        var result = await devices.RegisterAsync(ip, ct);
        if (result is null)
        {
            return Problem(statusCode: StatusCodes.Status429TooManyRequests,
                title: "Too many registrations", detail: "too many devices registered from this address");
        }

        return new RegisterDeviceRs { DeviceId = result.Value.DeviceId, Token = result.Value.Token };
    }
}
