using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;
using MobiusGame.Api.Auth;

namespace MobiusGame.Api.Idempotency;

/// <summary>
/// 要求 Idempotency-Key header，並確保同一個 key 只真的執行一次：
/// - 第一次：執行；成功（200）就記下回應，失敗就釋放 key。
/// - 重送且已完成：直接回傳記下的回應（不再呼叫 AI、不再扣額度），加上 Idempotent-Replayed: true。
/// - 重送但前一次還在處理：409。
/// - 同一個 key 但請求內容不同：422。
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class IdempotentAttribute : Attribute, IFilterFactory
{
    public const string HeaderName = "Idempotency-Key";
    public const string ReplayedHeader = "Idempotent-Replayed";
    private const int MaxKeyLength = 64;

    public bool IsReusable => false;

    public IFilterMetadata CreateInstance(IServiceProvider services) =>
        new Filter(
            services.GetRequiredService<IdempotencyStore>(),
            services.GetRequiredService<IOptions<Microsoft.AspNetCore.Mvc.JsonOptions>>().Value.JsonSerializerOptions);

    private sealed class Filter(IdempotencyStore store, JsonSerializerOptions json) : IAsyncActionFilter
    {
        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            var http = context.HttpContext;
            var key = http.Request.Headers[HeaderName].ToString();
            if (key.Length is 0 or > MaxKeyLength)
            {
                context.Result = Problem(StatusCodes.Status400BadRequest, $"{HeaderName} header is required (1-{MaxKeyLength} chars)");
                return;
            }

            var deviceId = http.User.DeviceId();

            // 用「綁定後的請求物件」算雜湊：同一個 key 必須對應同一份請求內容
            // （排除 CancellationToken 這類非請求內容的參數）
            var body = context.ActionArguments.Values.Where(v => v is not null and not CancellationToken).ToList();
            var requestHash = Hashing.Sha256Hex(JsonSerializer.Serialize(body, json));

            var begin = await store.TryBeginAsync(deviceId, key, requestHash, http.RequestAborted);
            switch (begin.Kind)
            {
                case BeginKind.Replay:
                    http.Response.Headers[ReplayedHeader] = "true";
                    context.Result = new ContentResult
                    {
                        StatusCode = StatusCodes.Status200OK,
                        ContentType = "application/json; charset=utf-8",
                        Content = begin.StoredResponse,
                    };
                    return;
                case BeginKind.InProgress:
                    context.Result = Problem(StatusCodes.Status409Conflict, "a request with this Idempotency-Key is still in progress");
                    return;
                case BeginKind.Mismatch:
                    context.Result = Problem(StatusCodes.Status422UnprocessableEntity, "Idempotency-Key was already used with a different request");
                    return;
            }

            ActionExecutedContext? executed = null;
            try
            {
                executed = await next();
            }
            finally
            {
                if (executed is { Exception: null, Result: ObjectResult { Value: not null } ok }
                    && (ok.StatusCode ?? StatusCodes.Status200OK) == StatusCodes.Status200OK)
                {
                    await store.CompleteAsync(deviceId, key, JsonSerializer.Serialize(ok.Value, ok.Value.GetType(), json));
                }
                else
                {
                    await store.ReleaseAsync(deviceId, key);
                }
            }
        }

        private static ObjectResult Problem(int status, string detail) => new(new ProblemDetails
        {
            Status = status,
            Detail = detail,
        })
        { StatusCode = status };
    }
}
