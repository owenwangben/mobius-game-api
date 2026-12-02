using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using MobiusGame.Api.Models;

namespace MobiusGame.Api.Narrative;

/// <summary>
/// 把 AI 回覆的文字解析成 <see cref="ModelReply"/>。
/// 模型有時會在 JSON 外面包說明文字或 ```json 區塊，所以取第一個 { 到最後一個 } 之間的內容
/// （與遊戲 llm_narrative.gd 的 _parse_reply 相同做法）。
/// </summary>
public static class ReplyParser
{
    public static bool TryParse(
        string raw,
        [NotNullWhen(true)] out ModelReply? reply,
        [NotNullWhen(false)] out string? error)
    {
        reply = null;
        var start = raw.IndexOf('{');
        var end = raw.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            error = "model did not return a JSON object";
            return false;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(raw.AsMemory(start, end - start + 1));
        }
        catch (JsonException)
        {
            error = "model returned malformed JSON";
            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "model did not return a JSON object";
                return false;
            }

            if (!root.TryGetProperty("text", out var textEl) || textEl.ValueKind != JsonValueKind.String)
            {
                error = "text missing";
                return false;
            }

            if (!TryReadCitedFacts(root, out var cited))
            {
                error = "cited_facts must be an array of strings";
                return false;
            }

            if (!TryReadIntents(root, out var intents))
            {
                error = "malformed intent";
                return false;
            }

            reply = new ModelReply(textEl.GetString()!, cited, intents);
            error = null;
            return true;
        }
    }

    private static bool TryReadCitedFacts(JsonElement root, out List<string> cited)
    {
        cited = [];
        if (!root.TryGetProperty("cited_facts", out var el))
        {
            return true; // 沒給就當成空陣列
        }

        if (el.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            cited.Add(item.GetString()!);
        }

        return true;
    }

    private static bool TryReadIntents(JsonElement root, out List<Intent> intents)
    {
        intents = [];
        if (!root.TryGetProperty("intents", out var el))
        {
            return true;
        }

        if (el.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var target = "";
            if (item.TryGetProperty("target", out var targetEl))
            {
                if (targetEl.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                target = targetEl.GetString()!;
            }

            intents.Add(new Intent { Type = type.GetString()!, Target = target });
        }

        return true;
    }
}
