using MobiusGame.Api.Narrative;

namespace MobiusGame.Api.Upstream;

/// <summary>呼叫上游 AI 服務，回傳模型產生的文字與用量。</summary>
public interface ILlmClient
{
    /// <exception cref="UpstreamException">上游逾時、連不上、或回傳非 200。</exception>
    Task<LlmCompletion> CompleteAsync(Prompt prompt, CancellationToken cancellationToken);
}

/// <summary>
/// 模型回覆。token 數取自上游回應的 usage；上游沒給時為 null，由呼叫端用保守值計費。
/// </summary>
public sealed record LlmCompletion(string Text, int? InputTokens, int? OutputTokens);

/// <summary>上游 AI 服務失敗。Reason 只放我們自己的描述，不轉傳上游的錯誤內容。</summary>
public sealed class UpstreamException(string reason, Exception? inner = null) : Exception(reason, inner)
{
    public string Reason { get; } = reason;
}
