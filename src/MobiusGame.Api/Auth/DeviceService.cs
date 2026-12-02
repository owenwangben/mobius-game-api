using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Npgsql;

namespace MobiusGame.Api.Auth;

public sealed class DeviceService(NpgsqlDataSource db, IOptions<RegistrationOptions> options, TimeProvider clock)
{
    public const string TokenPrefix = "mbx_";

    /// <summary>註冊一台裝置。同一個 IP 一小時內超過上限時回傳 null。</summary>
    public async Task<(string DeviceId, string Token)?> RegisterAsync(string? ip, CancellationToken ct)
    {
        var opt = options.Value;
        var now = clock.GetUtcNow();
        var ipHash = Hashing.IpHash(ip, opt.IpHashSalt);

        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        // 同一個 IP 的註冊排隊進行：避免兩個請求同時數到 4、同時寫入，變成 6 台
        await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@ip, 0))", conn, tx))
        {
            lockCmd.Parameters.AddWithValue("ip", ipHash);
            await lockCmd.ExecuteNonQueryAsync(ct);
        }

        await using (var countCmd = new NpgsqlCommand(
            "SELECT count(*) FROM devices WHERE created_ip_hash = @ip AND created_at > @since", conn, tx))
        {
            countCmd.Parameters.AddWithValue("ip", ipHash);
            countCmd.Parameters.AddWithValue("since", now.AddHours(-1));
            var count = (long)(await countCmd.ExecuteScalarAsync(ct))!;
            if (count >= opt.MaxDevicesPerIpPerHour)
            {
                return null; // 交易未提交，dispose 時自動回滾並釋放鎖
            }
        }

        var deviceId = "dev_" + Guid.CreateVersion7().ToString("N");
        var token = TokenPrefix + Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

        await using (var insert = new NpgsqlCommand(
            "INSERT INTO devices (id, token_hash, created_at, created_ip_hash) VALUES (@id, @hash, @now, @ip)", conn, tx))
        {
            insert.Parameters.AddWithValue("id", deviceId);
            insert.Parameters.AddWithValue("hash", Hashing.Sha256Hex(token));
            insert.Parameters.AddWithValue("now", now);
            insert.Parameters.AddWithValue("ip", ipHash);
            await insert.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return (deviceId, token);
    }

    /// <summary>用 token 找出啟用中的裝置；找不到或已封鎖回傳 null。</summary>
    public async Task<string?> FindActiveDeviceAsync(string token, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("SELECT id FROM devices WHERE token_hash = @hash AND status = 'active'");
        cmd.Parameters.AddWithValue("hash", Hashing.Sha256Hex(token));
        return (string?)await cmd.ExecuteScalarAsync(ct);
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
