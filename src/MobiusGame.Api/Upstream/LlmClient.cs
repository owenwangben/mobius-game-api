using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using MobiusGame.Api.Narrative;

namespace MobiusGame.Api.Upstream;

/// <summary>
/// 支援兩種常見格式：Anthropic Messages 與 OpenAI Chat Completions（很多本機模型伺服器也用後者）。
/// 對應遊戲 llm_narrative.gd 的 ask()。
/// </summary>
public sealed class LlmClient(HttpClient http, IOptions<LlmOptions> options, ILogger<LlmClient> logger) : ILlmClient
{
    private readonly LlmOptions _opt = options.Value;

    public async Task<LlmCompletion> CompleteAsync(Prompt prompt, CancellationToken cancellationToken)
    {
        using var request = BuildRequest(prompt);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(_opt.TimeoutSeconds));

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, timeout.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new UpstreamException("upstream timeout", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new UpstreamException("upstream unreachable", ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Upstream returned HTTP {Status}", (int)response.StatusCode);
                throw new UpstreamException($"upstream HTTP {(int)response.StatusCode}");
            }

            JsonNode? body;
            try
            {
                body = await response.Content.ReadFromJsonAsync<JsonNode>(cancellationToken);
            }
            catch (JsonException ex)
            {
                throw new UpstreamException("upstream returned non-JSON body", ex);
            }

            var text = ExtractText(body) ?? throw new UpstreamException("upstream reply has no text content");
            var (input, output) = ExtractUsage(body);
            return new LlmCompletion(text, input, output);
        }
    }

    private (int? Input, int? Output) ExtractUsage(JsonNode? body)
    {
        var usage = body?["usage"];
        // Anthropic：input_tokens / output_tokens；OpenAI：prompt_tokens / completion_tokens
        var input = IsAnthropic ? usage?["input_tokens"] : usage?["prompt_tokens"];
        var output = IsAnthropic ? usage?["output_tokens"] : usage?["completion_tokens"];
        return (ReadInt(input), ReadInt(output));
    }

    private static int? ReadInt(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<int>(out var n) && n >= 0 ? n : null;

    private HttpRequestMessage BuildRequest(Prompt prompt)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, _opt.Url);
        JsonObject body;

        if (IsAnthropic)
        {
            request.Headers.Add("anthropic-version", "2023-06-01");
            if (_opt.Key.Length > 0)
            {
                request.Headers.Add("x-api-key", _opt.Key);
            }

            body = new JsonObject
            {
                ["model"] = _opt.Model,
                ["max_tokens"] = _opt.MaxTokens,
                ["system"] = prompt.System,
                ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = prompt.User }),
            };
        }
        else
        {
            if (_opt.Key.Length > 0)
            {
                request.Headers.Authorization = new("Bearer", _opt.Key);
            }

            body = new JsonObject
            {
                ["model"] = _opt.Model,
                ["max_tokens"] = _opt.MaxTokens,
                ["messages"] = new JsonArray(
                    new JsonObject { ["role"] = "system", ["content"] = prompt.System },
                    new JsonObject { ["role"] = "user", ["content"] = prompt.User }),
            };
            if (_opt.JsonMode)
            {
                body["response_format"] = new JsonObject { ["type"] = "json_object" };
            }
        }

        request.Content = JsonContent.Create(body);
        return request;
    }

    private string? ExtractText(JsonNode? body)
    {
        if (IsAnthropic)
        {
            // { "content": [ { "type": "text", "text": "..." } ] }
            return body?["content"]?.AsArray()
                .FirstOrDefault(b => b?["type"]?.GetValue<string>() == "text")?["text"]?.GetValue<string>();
        }

        // { "choices": [ { "message": { "content": "..." } } ] }
        return body?["choices"]?[0]?["message"]?["content"]?.GetValue<string>();
    }

    private bool IsAnthropic => string.Equals(_opt.Format, "anthropic", StringComparison.OrdinalIgnoreCase);
}
