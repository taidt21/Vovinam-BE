using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;
using VovinamApi.Hubs;
using VovinamApi.Models;

namespace VovinamApi.Services;

// Phiếu đã công bố phải tồn tại ngay cả khi SQLite đang bị khóa và máy chủ dừng.
// Mỗi tệp chứa một giao dịch. Thứ tự tên tệp là thứ tự chấm trong từng sân.
public sealed class PressJournal(IServiceScopeFactory scopes, IHubContext<MatchHub> hub,
    ILogger<PressJournal> logger) : BackgroundService
{
    internal static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "pending-presses");
    internal sealed record Entry(string Court, Guid Match, string? Run, string? Snapshot,
        LiveCourtStateStore.LogEntry Press, LiveCourtStateStore.LogEntry? Score);
    private sealed record Work(string Path, Entry Data)
    {
        internal readonly TaskCompletionSource Saved = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Channel<Work> _queue = Channel.CreateUnbounded<Work>(new() { SingleReader = true });
    private readonly ConcurrentDictionary<string, Work> _last = new();
    private FileStream? _owner;
    private long _sequence;
    private int _count;
    private volatile bool _delayed;
    internal bool Delayed => _delayed;
    internal bool HasPending => Volatile.Read(ref _count) != 0;

    public override async Task StartAsync(CancellationToken token)
    {
        Directory.CreateDirectory(Folder);
        _owner = File.Open(Path.Combine(Folder, "writer.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        // Phục hồi trước khi nhận kết nối. Tệp .tmp chưa bao giờ được công bố.
        foreach (var path in Directory.GetFiles(Folder, "*.press").Order(StringComparer.Ordinal))
        {
            var entry = JsonSerializer.Deserialize<Entry>(await File.ReadAllBytesAsync(path, token))
                ?? throw new InvalidDataException($"Không đọc được phiếu {path}");
            await PersistAsync(entry, token);
            File.Delete(path);
        }
        await base.StartAsync(token);
    }

    // Chạy dưới khóa sân. Ghi tệp tạm trước, chỉ công bố sau khi đổi tên thành công.
    internal async Task PublishAsync(Entry entry, Func<Task> publish)
    {
        if (Interlocked.Increment(ref _count) > 4096)
        {
            Interlocked.Decrement(ref _count);
            throw new HubException("Hàng đợi đã đầy. Dừng chấm và kiểm tra ổ đĩa máy chủ.");
        }

        var name = $"{Interlocked.Increment(ref _sequence):D19}-{entry.Press.Id}.press";
        var item = new Work(Path.Combine(Folder, name), entry);
        var temp = item.Path + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, entry);
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, item.Path);
        }
        catch
        {
            Interlocked.Decrement(ref _count);
            throw;
        }

        _last[entry.Court] = item;
        try { await publish(); }
        finally
        {
            // Không giữ DbContext hoặc Hub của yêu cầu khi chạy nền.
            // Nếu đang tắt máy, tệp còn lại sẽ được phục hồi ở lần chạy sau.
            _queue.Writer.TryWrite(item);
        }
    }

    // Lệnh thay đổi trận và chốt kết quả phải đi sau mọi phiếu đã nhận của sân.
    internal async Task FlushCourtAsync(string court)
    {
        if (!_last.TryGetValue(court, out var tail)) return;
        try { await tail.Saved.Task.WaitAsync(TimeSpan.FromSeconds(1)); }
        catch (TimeoutException)
        {
            throw new HubException("Điểm đang chờ lưu SQLite. Vui lòng thử lại khi đồng bộ xong.");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        await foreach (var item in _queue.Reader.ReadAllAsync(token))
        {
            var delay = 200;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    await PersistAsync(item.Data, token);
                    File.Delete(item.Path);
                    break;
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    logger.LogError(ex, "Chưa lưu phiếu {Id}, sẽ thử lại", item.Data.Press.Id);
                    await ReportDelayAsync(true, token);
                    await Task.Delay(delay, token);
                    delay = Math.Min(delay * 2, 3000);
                }
            }

            // Không xóa mốc của phiếu mới hơn khi nó vừa vào cùng sân.
            _last.TryRemove(new KeyValuePair<string, Work>(item.Data.Court, item));
            Interlocked.Decrement(ref _count);
            item.Saved.TrySetResult();
            if (!HasPending) await ReportDelayAsync(false, token);
        }
    }

    private async Task ReportDelayAsync(bool delayed, CancellationToken token)
    {
        if (_delayed == delayed) return;
        _delayed = delayed;
        try { await hub.Clients.All.SendAsync("PressStorageDelayed", delayed, token); }
        catch (Exception ex) { logger.LogWarning(ex, "Không báo được trạng thái lưu điểm"); }
    }

    private async Task PersistAsync(Entry entry, CancellationToken token)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        // BEGIN IMMEDIATE dùng timeout của kết nối, khác timeout câu lệnh EF.
        ((Microsoft.Data.Sqlite.SqliteConnection)db.Database.GetDbConnection()).DefaultTimeout = 1;
        db.Database.SetCommandTimeout(1);
        await using var tx = await db.Database.BeginTransactionAsync(token);
        // Nếu đã commit nhưng chưa kịp xóa tệp thì không áp lại tỷ số cũ.
        var id = Guid.Parse(entry.Press.Id);
        if (await db.MatchLogEntries.AnyAsync(x => x.Id == id, token)) return;

        var snapshot = await db.MatchLiveSnapshots.SingleAsync(s => s.Id == entry.Match, token);
        var current = JsonNode.Parse(snapshot.StateJson);
        if ((string?)current?["matchRunId"] != entry.Run || (string?)current?["courtId"] != entry.Court ||
            !await db.Matches.AnyAsync(m => m.Id == entry.Match && m.CourtId == entry.Court &&
                m.TrangThai == "dang_thi", token))
            throw new InvalidDataException("Phiếu không khớp lượt đấu đang diễn ra. Cần đối chiếu dữ liệu sân.");

        void Add(LiveCourtStateStore.LogEntry row) => db.MatchLogEntries.Add(new MatchLogEntryRecord
        {
            Id = Guid.Parse(row.Id), MatchId = entry.Match, Luc = row.Luc,
            NoiDung = row.NoiDung, MatchTimeLabel = row.MatchTimeLabel, GiamDinhId = row.GiamDinhId
        });
        Add(entry.Press);
        if (entry.Score != null && entry.Snapshot != null)
        {
            Add(entry.Score);
            snapshot.StateJson = entry.Snapshot;
            snapshot.CapNhatLuc = DateTimeOffset.UtcNow;
        }
        await db.SaveChangesAsync(token);
        await tx.CommitAsync(token);
    }

    public override async Task StopAsync(CancellationToken token)
    {
        _queue.Writer.TryComplete();
        if (ExecuteTask != null)
            await Task.WhenAny(ExecuteTask, Task.Delay(TimeSpan.FromSeconds(3), token));
        await base.StopAsync(token);
    }

    public override void Dispose()
    {
        base.Dispose();
        _owner?.Dispose();
    }
}
