namespace MobiusGame.Api.Auth;

public sealed class RegistrationOptions
{
    public const string Section = "Registration";

    /// <summary>同一個 IP 每小時最多註冊幾台裝置。</summary>
    public int MaxDevicesPerIpPerHour { get; set; } = 5;

    /// <summary>IP 雜湊用的鹽。正式環境必須設定（Docker 由 .env 的 IP_HASH_SALT 提供）。</summary>
    public string IpHashSalt { get; set; } = "";
}
