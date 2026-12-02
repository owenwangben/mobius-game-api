namespace MobiusGame.Api.Billing;

public sealed class QuotaOptions
{
    public const string Section = "Quota";

    /// <summary>每台裝置每天（UTC）最多呼叫幾次。</summary>
    public int DeviceDailyCalls { get; set; } = 30;

    /// <summary>全站每天（UTC）的 AI 費用上限（美元）。</summary>
    public decimal BudgetDailyUsd { get; set; } = 1.00m;
}

/// <summary>
/// AI 服務的 token 單價（每一百萬 token 的美元）。
/// 預設值只是示範，正式使用前要依供應商公告的價格設定。
/// </summary>
public sealed class PricingOptions
{
    public const string Section = "Pricing";

    public decimal InputUsdPerMillionTokens { get; set; } = 1.00m;

    public decimal OutputUsdPerMillionTokens { get; set; } = 5.00m;

    public decimal Cost(int inputTokens, int outputTokens) =>
        (inputTokens * InputUsdPerMillionTokens + outputTokens * OutputUsdPerMillionTokens) / 1_000_000m;
}
