using MobiusGame.Api.Models;

namespace MobiusGame.Api.Narrative;

/// <summary>從 AI 回覆文字解析出的結構化結果（尚未經過規則驗證）。</summary>
public sealed record ModelReply(string Text, List<string> CitedFacts, List<Intent> Intents);
