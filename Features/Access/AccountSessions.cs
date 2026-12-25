using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;
using VovinamApi.Models;

namespace VovinamApi.Services;

// Token chỉ còn hiệu lực khi tài khoản còn tồn tại, đã gán sân và chưa đổi mật khẩu hoặc sân.
// Kết nối SignalR chỉ xác thực lúc mở nên phải ngắt riêng khi thu hồi.
public sealed class AccountSessions(IConfiguration config)
{
    internal const string AccountClaim = "accountId";
    internal const string StampClaim = "stamp";
    private readonly ConcurrentDictionary<string, (string Account, HubCallerContext Connection)> _connections = new();

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static string Stamp(BanThuKyAccount account) => Hash($"{account.PasswordHash}\n{account.CourtId}");
    internal string AdminStamp() => Hash($"{config["AdminAuth:Username"]}\n{config["AdminAuth:Password"]}");

    internal async Task<bool> IsValidAsync(ClaimsPrincipal? user, ApplicationDbContext db)
    {
        var stamp = user?.FindFirst(StampClaim)?.Value;
        if (stamp is null) return false;
        if (user!.IsInRole("Admin")) return stamp == AdminStamp();
        if (!Guid.TryParse(user.FindFirst(AccountClaim)?.Value, out var id)) return false;
        var account = await db.BanThuKyAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id);
        return account is not null && !string.IsNullOrEmpty(account.CourtId) && Stamp(account) == stamp;
    }

    // Ghi nhận trước rồi mới kiểm tra, để không lọt kết nối mở đúng lúc tài khoản bị xóa.
    internal async Task ConnectedAsync(HubCallerContext connection, ApplicationDbContext db)
    {
        if (connection.User?.FindFirst(AccountClaim)?.Value is not string account) return;
        _connections[connection.ConnectionId] = (account, connection);
        if (!await IsValidAsync(connection.User, db)) connection.Abort();
    }

    internal void Disconnected(HubCallerContext connection) => _connections.TryRemove(connection.ConnectionId, out _);

    internal void Revoke(Guid accountId)
    {
        foreach (var (account, connection) in _connections.Values)
            if (account == accountId.ToString()) connection.Abort();
    }
}
