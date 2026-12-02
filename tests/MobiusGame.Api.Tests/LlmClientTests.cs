using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MobiusGame.Api.Narrative;
using MobiusGame.Api.Upstream;

namespace MobiusGame.Api.Tests;

public class LlmClientTests
{
    private static readonly Prompt SamplePrompt = new("SYSTEM", """{"player_says":"hi"}""");

    private static LlmClient Client(StubHandler handler, string format = "anthropic", int timeoutSeconds = 5) =>
        new(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan },
            Options.Create(new LlmOptions
            {
                Format = format, Url = "http://upstream.test/v1", Key = "secret-key", Model = "m", TimeoutSeconds = timeoutSeconds,
            }),
            NullLogger<LlmClient>.Instance);

    [Fact]
    public async Task Anthropic_request_carries_key_and_prompt_and_reply_text_is_extracted()
    {
        var handler = new StubHandler(HttpStatusCode.OK, """{"content":[{"type":"text","text":"答案"}]}""");

        var text = (await Client(handler).CompleteAsync(SamplePrompt, CancellationToken.None)).Text;

        Assert.Equal("答案", text);
        var req = handler.LastRequest!;
        Assert.Equal("secret-key", req.Headers.GetValues("x-api-key").Single());
        Assert.Equal("2023-06-01", req.Headers.GetValues("anthropic-version").Single());
        using var body = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal("SYSTEM", body.RootElement.GetProperty("system").GetString());
        Assert.Equal(400, body.RootElement.GetProperty("max_tokens").GetInt32());
    }

    [Fact]
    public async Task OpenAi_request_uses_bearer_and_system_message()
    {
        var handler = new StubHandler(HttpStatusCode.OK, """{"choices":[{"message":{"content":"答案"}}]}""");

        var text = (await Client(handler, "openai").CompleteAsync(SamplePrompt, CancellationToken.None)).Text;

        Assert.Equal("答案", text);
        Assert.Equal("Bearer secret-key", handler.LastRequest!.Headers.Authorization!.ToString());
        using var body = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal("system", body.RootElement.GetProperty("messages")[0].GetProperty("role").GetString());
    }

    [Theory]
    [InlineData("anthropic", """{"content":[{"type":"text","text":"a"}],"usage":{"input_tokens":120,"output_tokens":40}}""", 120, 40)]
    [InlineData("openai", """{"choices":[{"message":{"content":"a"}}],"usage":{"prompt_tokens":120,"completion_tokens":40}}""", 120, 40)]
    [InlineData("anthropic", """{"content":[{"type":"text","text":"a"}]}""", null, null)]
    public async Task Usage_is_read_from_both_formats(string format, string body, int? input, int? output)
    {
        var completion = await Client(new StubHandler(HttpStatusCode.OK, body), format).CompleteAsync(SamplePrompt, CancellationToken.None);

        Assert.Equal(input, completion.InputTokens);
        Assert.Equal(output, completion.OutputTokens);
    }

    [Fact]
    public async Task Non_success_status_becomes_upstream_exception_without_leaking_body()
    {
        var handler = new StubHandler(HttpStatusCode.InternalServerError, "internal details");

        var ex = await Assert.ThrowsAsync<UpstreamException>(() => Client(handler).CompleteAsync(SamplePrompt, CancellationToken.None));

        Assert.Equal("upstream HTTP 500", ex.Reason);
    }

    [Fact]
    public async Task Slow_upstream_times_out()
    {
        var handler = new StubHandler(HttpStatusCode.OK, "{}", delay: TimeSpan.FromSeconds(5));

        var ex = await Assert.ThrowsAsync<UpstreamException>(
            () => Client(handler, timeoutSeconds: 1).CompleteAsync(SamplePrompt, CancellationToken.None));

        Assert.Equal("upstream timeout", ex.Reason);
    }

    [Fact]
    public async Task Reply_without_text_content_is_rejected()
    {
        var handler = new StubHandler(HttpStatusCode.OK, """{"content":[]}""");

        var ex = await Assert.ThrowsAsync<UpstreamException>(() => Client(handler).CompleteAsync(SamplePrompt, CancellationToken.None));

        Assert.Equal("upstream reply has no text content", ex.Reason);
    }

    private sealed class StubHandler(HttpStatusCode status, string body, TimeSpan? delay = null) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }

        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            LastRequest = request;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            if (delay is { } d)
            {
                await Task.Delay(d, ct);
            }

            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}

