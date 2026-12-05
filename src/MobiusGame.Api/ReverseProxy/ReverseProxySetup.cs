using System.Net;
using Microsoft.AspNetCore.HttpOverrides;
using AspNetIPNetwork = Microsoft.AspNetCore.HttpOverrides.IPNetwork;

namespace MobiusGame.Api.ReverseProxy;

/// <summary>
/// 放在反向代理（Cloudflare Tunnel、Nginx、雲端負載平衡器）後面時，連進來的 IP 都是代理的，
/// 註冊上限會變成所有玩家共用。設定 ReverseProxy:TrustedNetworks 後，只有從這些網段連進來的請求，
/// 才採用 X-Forwarded-For 裡由代理附加的那一個 IP（最右邊一個）。
///
/// 沒有設定就完全不看 X-Forwarded-For：不然任何人都能自己帶這個 header，偽造來源 IP 繞過上限。
/// </summary>
public static class ReverseProxySetup
{
    public const string ConfigKey = "ReverseProxy:TrustedNetworks";

    /// <summary>解析「逗號分隔的 CIDR 或單一 IP」，例如 <c>172.16.0.0/12, 10.0.0.5</c>。格式錯誤直接讓啟動失敗。</summary>
    public static IReadOnlyList<AspNetIPNetwork> ParseNetworks(string? value)
    {
        var networks = new List<AspNetIPNetwork>();
        foreach (var raw in (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = raw.Split('/');
            if (!IPAddress.TryParse(parts[0], out var address))
            {
                throw new InvalidOperationException($"{ConfigKey} 的「{raw}」不是有效的 IP 或 CIDR");
            }

            var maxPrefix = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128;
            var prefix = maxPrefix;
            if (parts.Length > 2 || (parts.Length == 2 && (!int.TryParse(parts[1], out prefix) || prefix < 0 || prefix > maxPrefix)))
            {
                throw new InvalidOperationException($"{ConfigKey} 的「{raw}」前綴長度不正確");
            }

            networks.Add(new AspNetIPNetwork(address, prefix));
        }

        return networks;
    }

    /// <summary>有設定信任網段才掛上 ForwardedHeaders；要放在所有會讀 RemoteIpAddress 的 middleware 之前。</summary>
    public static void UseTrustedForwardedHeaders(this WebApplication app)
    {
        var networks = ParseNetworks(app.Configuration[ConfigKey]);
        if (networks.Count == 0)
        {
            return;
        }

        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor,
            // 只取最右邊一個：那是信任的代理自己附加的；更左邊的值是用戶端可以任意填的
            ForwardLimit = 1,
        };
        // 預設會信任 localhost，這裡清掉，只信任明確設定的網段
        options.KnownNetworks.Clear();
        options.KnownProxies.Clear();
        foreach (var network in networks)
        {
            options.KnownNetworks.Add(network);
        }

        app.UseForwardedHeaders(options);
    }
}
