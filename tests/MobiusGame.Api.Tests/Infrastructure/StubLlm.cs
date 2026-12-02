using MobiusGame.Api.Narrative;
using MobiusGame.Api.Upstream;

namespace MobiusGame.Api.Tests.Infrastructure;

/// <summary>假的上游 AI：回傳固定文字或丟出例外，並記錄被呼叫幾次。</summary>
public sealed class StubLlm : ILlmClient
{
    private readonly string? _reply;
    private readonly UpstreamException? _error;
    private int _calls;

    public StubLlm(string reply, int inputTokens = 100, int outputTokens = 50)
    {
        _reply = reply;
        InputTokens = inputTokens;
        OutputTokens = outputTokens;
    }

    public StubLlm(UpstreamException error) => _error = error;

    public int InputTokens { get; }

    public int OutputTokens { get; }

    public int Calls => Volatile.Read(ref _calls);

    /// <summary>每次呼叫前等待的時間，讓併發請求真的重疊。</summary>
    public TimeSpan Delay { get; init; }

    /// <summary>設定後，呼叫會停在這裡直到被放行（測試「處理中」狀態用）。</summary>
    public TaskCompletionSource? Gate { get; init; }

    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<LlmCompletion> CompleteAsync(Prompt prompt, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        Entered.TrySetResult();
        if (Gate is not null)
        {
            await Gate.Task;
        }

        if (Delay > TimeSpan.Zero)
        {
            await Task.Delay(Delay, cancellationToken);
        }

        if (_error is not null)
        {
            throw _error;
        }

        return new LlmCompletion(_reply!, InputTokens, OutputTokens);
    }
}
