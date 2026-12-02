using System.Security.Cryptography;
using System.Text;

namespace MobiusGame.Api.Auth;

public static class Hashing
{
    /// <summary>
    /// SHA-256（小寫 hex）。token 是 32 bytes 的隨機值，不怕字典攻擊，所以不需要 bcrypt 這類慢雜湊。
    /// </summary>
    public static string Sha256Hex(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>
    /// IP 加鹽後雜湊。IPv4 只有約 43 億種，不加鹽的雜湊可以被窮舉還原。
    /// </summary>
    public static string IpHash(string? ip, string salt) => Sha256Hex(salt + "|" + (ip ?? "unknown"));
}
