using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;
using VovinamApi.Hubs;

namespace VovinamApi.Services;

// Kết thúc hiệp và hết giờ y tế ngay trên máy chủ, không phụ thuộc máy thư ký còn mở trang hay không.
// Đồng thời ghi lại mỗi giây lúc máy chủ còn chạy, để khởi động lại biết trận dừng ở thời điểm nào.
public sealed class CourtClockService(IServiceScopeFactory scopes, LiveCourtStateStore store,
    IHubContext<MatchHub> hub, TournamentResetGate gate, ILogger<CourtClockService> logger) : BackgroundService
{
    private static readonly string AliveFile = Path.Combine(AppContext.BaseDirectory, "clock-alive.txt");
    private readonly ConcurrentDictionary<string, byte> _ending = new();
    private readonly Dictionary<string, string?> _rung = new();
    private HashSet<string> _toRestore = [];

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    // Chạy sau PressJournal và trước khi nhận kết nối, nên màn hình đầu tiên vào sân đã thấy trận tạm dừng.
    public override async Task StartAsync(CancellationToken token)
    {
        store.LastAlive = ReadAlive();
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var courts = await db.Matches.Where(m => m.TrangThai == "dang_thi" && m.CourtId != null)
                .Select(m => m.CourtId!).ToListAsync(token);
            courts.AddRange(await db.QuyenLiveSnapshots.Select(q => q.CourtId).ToListAsync(token));
            _toRestore = [.. courts];
        }
        await RestoreAsync();
        await base.StartAsync(token);
    }

    protected override Task ExecuteAsync(CancellationToken token) =>
        Task.WhenAll(WatchAsync(token), KeepAliveAsync(token));

    private async Task RestoreAsync()
    {
        foreach (var court in _toRestore.ToArray())
        {
            if (!gate.TryEnter()) return;
            try
            {
                await store.WithLiveCourtLockAsync(court, async () =>
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await CourtSnapshots.RestoreAsync(
                        scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), store, court);
                    await hub.Clients.Group(MatchHub.GroupName(court))
                        .SendAsync("CourtSnapshot", court, store.GetSnapshot(court));
                });
                _toRestore.Remove(court);
            }
            catch (HubException) { } // Phiếu của sân còn đang được khôi phục, thử lại sau một giây.
            catch (Exception ex) { logger.LogError(ex, "Chưa khôi phục được sân {Court}, sẽ thử lại", court); }
            finally { gate.Leave(); }
        }
    }

    private async Task WatchAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
                foreach (var (court, state) in store.LiveMatches())
                {
                    // Bản trạng thái hỏng của một sân không được làm dừng đồng hồ của các sân khác.
                    try
                    {
                        if (!CombatClock.Expired(state, Now)) continue;
                        RingOnce(court, state);
                        // Mỗi sân một tác vụ riêng, sân đang chờ ghi đĩa không làm chậm sân khác.
                        if (_ending.TryAdd(court, 0)) _ = EndAsync(court, token);
                    }
                    catch (Exception ex) { logger.LogError(ex, "Không đọc được đồng hồ sân {Court}", court); }
                }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    // Chuông báo đúng lúc hết giờ, không chờ ghi DB. Đây là tín hiệu một lần, màn hình
    // nối lại sau đó không nhận được nên không reo nhầm.
    private void RingOnce(string court, JsonObject state)
    {
        if ((string?)state["trangThai"] != "dang_thi") return;
        var session = (string?)state["pressSessionId"];
        if (_rung.TryGetValue(court, out var last) && last == session) return;
        _rung[court] = session;
        _ = SendBellAsync(court, (string?)state["matchId"]);
    }

    private async Task SendBellAsync(string court, string? matchId)
    {
        try { await hub.Clients.Group(MatchHub.GroupName(court)).SendAsync("RoundTimeUp", court, matchId); }
        catch (Exception ex) { logger.LogWarning(ex, "Không gửi được chuông hết giờ sân {Court}", court); }
    }

    private async Task EndAsync(string court, CancellationToken token)
    {
        try
        {
            if (!gate.TryEnter()) return;
            try
            {
                await store.WithCourtLockAsync(court, async () =>
                {
                    // Thư ký có thể vừa tạm dừng hoặc kết thúc trong lúc chờ khóa sân.
                    if (store.GetMatchState(court) is not JsonObject current || !CombatClock.Expired(current, Now)) return;
                    await using var scope = scopes.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                    var extraRound = await db.Tournaments.OrderBy(t => t.Id)
                        .Select(t => t.ChoPhepHiepPhu).FirstOrDefaultAsync(token);
                    var next = (JsonObject)current.DeepClone();
                    CombatClock.Expire(next, extraRound, Now);
                    var log = CombatClock.DescribeMedical(current, next) is string text
                        ? new LiveCourtStateStore.LogEntry
                        {
                            Luc = DateTimeOffset.UtcNow,
                            NoiDung = text,
                            MatchTimeLabel = CombatClock.Label(current, Now),
                        } : null;
                    await CourtSnapshots.CommitMatchAsync(db, store, court, next, log);
                    var group = hub.Clients.Group(MatchHub.GroupName(court));
                    await group.SendAsync("MatchStateUpdated", court, next);
                    if (log != null) await group.SendAsync("LogEntryAdded", court, log);
                });
            }
            finally { gate.Leave(); }
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            // HubException: điểm đang chờ lưu, PressJournal đã tự báo.
            if (ex is not HubException) logger.LogError(ex, "Chưa kết thúc được hiệp ở sân {Court}, sẽ thử lại", court);
            await Task.Delay(500, CancellationToken.None);
        }
        catch (OperationCanceledException) { }
        finally { _ending.TryRemove(court, out _); }
    }

    private async Task KeepAliveAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var failed = false;
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                if (_toRestore.Count > 0) await RestoreAsync();
                try
                {
                    if (!store.HasRunningClock()) continue;
                    // Luôn 13 chữ số nên ghi đè tại chỗ. Mất điện giữa chừng chỉ lệch mốc này, không hỏng điểm.
                    using var file = new FileStream(AliveFile, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
                    file.Write(Encoding.ASCII.GetBytes(Now.ToString(CultureInfo.InvariantCulture)));
                    file.Flush(flushToDisk: true);
                    failed = false;
                }
                catch (Exception ex)
                {
                    if (!failed) logger.LogWarning(ex, "Không ghi được {File}", AliveFile);
                    failed = true;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private static long ReadAlive()
    {
        try { return long.TryParse(File.ReadAllText(AliveFile), CultureInfo.InvariantCulture, out var ms) ? ms : 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }
}
