namespace MobiusGame.Api.Models;

/// <summary>
/// 請求與回覆的大小上限，集中在一處方便調整。
/// </summary>
public static class NarrativeLimits
{
    /// <summary>單一請求 body 上限（bytes），超過回 413。</summary>
    public const int MaxRequestBodyBytes = 16 * 1024;

    /// <summary>玩家輸入的字數上限。</summary>
    public const int MaxPlayerSaysLength = 200;

    public const int MaxAllowedClaims = 20;

    public const int MaxListItems = 30;

    /// <summary>AI 回覆文字上限，與遊戲 response_validator.gd 的 MAX_TEXT 相同。</summary>
    public const int MaxReplyTextLength = 600;
}
