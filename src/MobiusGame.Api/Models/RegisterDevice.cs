namespace MobiusGame.Api.Models;

/// <summary>註冊裝置請求。目前不需要欄位；之後要記錄遊戲版本、平台時再加。</summary>
public sealed class RegisterDeviceRq;

public sealed class RegisterDeviceRs
{
    public string DeviceId { get; init; } = "";

    /// <summary>只在註冊時回傳這一次；伺服器只存雜湊值。</summary>
    public string Token { get; init; } = "";
}
