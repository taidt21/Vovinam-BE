using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;
using VovinamApi.Hubs;
using VovinamApi.Models;

namespace VovinamApi.Services;

// Phiếu đã công bố phải tồn tại ngay cả khi cơ sở dữ liệu chưa ghi được và máy chủ dừng.
// Mỗi tệp chứa một giao dịch. Thứ tự tên tệp là thứ tự chấm trong từng sân.
public sealed class PressJournal(IServiceScopeFactory scopes, IHubContext<MatchHub> hub,
    ILogger<PressJournal> logger) : IHostedService, IDisposable
{
    internal static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "pending-presses");
    // Press là null khi thư ký tạm dừng: chỉ có trạng thái mới, không có phiếu nào.
    internal sealed record Entry(string Court, Guid Match, string? Run, string? Snapshot,
        LiveCourtStateStore.LogEntry? Press, LiveCourtStateStore.LogEntry? Score);
    private sealed record Work(string Path, Entry Data)
    {
        internal readonly TaskCompletionSource Saved = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class CourtQueue(string court)
    {
        internal readonly string Court = court;
        internal readonly Channel<Work> Items = Channel.CreateUnbounded<Work>(new() { SingleReader = true });
        internal Task Worker = Task.CompletedTask;
        internal Task Recovery = Task.CompletedTask;
        internal Work? Last;
        internal int Count;
        internal volatile bool Delayed;
    }

    // Chỉ khóa danh sách khi tra cứu, tạo hoặc đóng hàng đợi. Không giữ khóa khi ghi.
    private readonly Dictionary<string, CourtQueue> _courts = new();
    private readonly CancellationTokenSource _stop = new();
    private long _sequence;
    private bool _stopping;

    private CourtQueue? Find(string court)
    {
        lock (_courts) return _courts.GetValueOrDefault(court);
    }

    internal bool IsDelayed(string court) => Find(court)?.Delayed == true;
    internal bool IsRecovering(string court) => Find(court)?.Recovery.IsCompleted == false;
    internal bool HasPending
    {
        get { lock (_courts) return _courts.Values.Any(q => Volatile.Read(ref q.Count) != 0); }
    }

    public async Task StartAsync(CancellationToken token)
    {
        Directory.CreateDirectory(Folder);
        // Phục hồi theo đúng thứ tự. Nếu một sân lỗi, giữ lại cả phần đuôi
        // của sân đó để thử lại. Không cho sân này dùng tỷ số cũ trong lúc chờ.
        foreach (var path in Directory.GetFiles(Folder, "*.press").Order(StringComparer.Ordinal))
        {
            var entry = JsonSerializer.Deserialize<Entry>(await File.ReadAllBytesAsync(path, token))
                ?? throw new InvalidDataException($"Không đọc được phiếu {path}");
            if (!_courts.TryGetValue(entry.Court, out var queue))
            {
                try
                {
                    await PersistAsync(entry, token);
                    File.Delete(path);
                    continue;
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    logger.LogError(ex, "Sân {Court} đang chờ khôi phục {File}", entry.Court, Path.GetFileName(path));
                    queue = new CourtQueue(entry.Court) { Delayed = true };
                    _courts.Add(entry.Court, queue);
                }
            }
            var item = new Work(path, entry);
            queue.Count++;
            queue.Last = item;
            queue.Recovery = item.Saved.Task;
            queue.Items.Writer.TryWrite(item);
        }
        foreach (var queue in _courts.Values)
            queue.Worker = Task.Run(() => DrainAsync(queue, _stop.Token));
    }

    // Mỗi sân có đúng một tác vụ đọc FIFO. Khóa sân của LiveCourtStateStore
    // đã đảm bảo thứ tự từ lúc nhận phiếu đến khi công bố và đưa vào hàng.
    // mustPublish: vẫn công bố khi hàng đợi đầy hoặc không ghi được tệp, chỉ giữ trong bộ nhớ chờ lưu.
    internal async Task PublishAsync(Entry entry, Func<Task> publish, bool mustPublish = false)
    {
        CourtQueue queue;
        lock (_courts)
        {
            if (_stopping) throw new HubException("Máy chủ đang dừng.");
            if (!_courts.TryGetValue(entry.Court, out queue!))
            {
                queue = new CourtQueue(entry.Court);
                _courts.Add(entry.Court, queue);
                queue.Worker = DrainAsync(queue, _stop.Token);
            }
        }
        if (Interlocked.Increment(ref queue.Count) > 4096 && !mustPublish)
        {
            Interlocked.Decrement(ref queue.Count);
            throw new HubException("Hàng đợi của sân đã đầy. Dừng chấm và kiểm tra ổ đĩa máy chủ.");
        }

        var name = $"{Interlocked.Increment(ref _sequence):D19}-{entry.Press?.Id ?? Guid.NewGuid().ToString("N")}.press";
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
        catch (Exception ex) when (mustPublish)
        {
            logger.LogError(ex, "Sân {Court} không ghi được {File}, vẫn áp dụng và chờ lưu", entry.Court, name);
        }
        catch
        {
            Interlocked.Decrement(ref queue.Count);
            throw;
        }

        Volatile.Write(ref queue.Last, item);
        try { await publish(); }
        finally
        {
            // Nếu máy chủ đang dừng, phiếu còn trên đĩa được phục hồi lần sau.
            queue.Items.Writer.TryWrite(item);
        }
    }

    internal async Task FlushCourtAsync(string court)
    {
        var queue = Find(court);
        if (queue == null || Volatile.Read(ref queue.Last) is not { } tail) return;
        try { await tail.Saved.Task.WaitAsync(TimeSpan.FromSeconds(1)); }
        catch (TimeoutException)
        {
            throw new HubException("Điểm hoặc lệnh tạm dừng đang chờ lưu vào cơ sở dữ liệu. Vui lòng thử lại khi đồng bộ xong.");
        }
    }

    private async Task DrainAsync(CourtQueue queue, CancellationToken token)
    {
        await foreach (var item in queue.Items.Reader.ReadAllAsync(token))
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
                    logger.LogError(ex, "Sân {Court} chưa lưu {File}, sẽ thử lại", queue.Court, Path.GetFileName(item.Path));
                    await ReportDelayAsync(queue, true, token);
                    await Task.Delay(delay, token);
                    delay = Math.Min(delay * 2, 3000);
                }
            }

            Interlocked.CompareExchange(ref queue.Last, null, item);
            var remaining = Interlocked.Decrement(ref queue.Count);
            item.Saved.TrySetResult();
            if (remaining == 0) await ReportDelayAsync(queue, false, token);
        }
    }

    private async Task ReportDelayAsync(CourtQueue queue, bool delayed, CancellationToken token)
    {
        if (queue.Delayed == delayed) return;
        queue.Delayed = delayed;
        try
        {
            await hub.Clients.Group(MatchHub.GroupName(queue.Court))
                .SendAsync("PressStorageDelayed", delayed, queue.Court, token);
        }
        catch (Exception ex) { logger.LogWarning(ex, "Không báo được trạng thái lưu sân {Court}", queue.Court); }
    }

    private async Task PersistAsync(Entry entry, CancellationToken token)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        // Một worker và một giao dịch riêng cho mỗi sân.
        await SaveEntryAsync(db, entry, token);
    }

    private static async Task SaveEntryAsync(ApplicationDbContext db, Entry entry, CancellationToken token)
    {
        await using var tx = await db.Database.BeginTransactionAsync(token);
        // Nếu đã commit nhưng chưa kịp xóa tệp thì không áp lại tỷ số cũ.
        // Lệnh tạm dừng không có phiếu, áp lại vẫn ra cùng trạng thái vì lệnh sau phải chờ nó lưu xong.
        if (entry.Press != null && Guid.Parse(entry.Press.Id) is var id && await db.MatchLogEntries.AnyAsync(x => x.Id == id, token)) return;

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
        if (entry.Press != null) Add(entry.Press);
        if (entry.Score != null) Add(entry.Score);
        if (entry.Snapshot != null)
        {
            snapshot.StateJson = entry.Snapshot;
            snapshot.CapNhatLuc = DateTimeOffset.UtcNow;
        }
        await db.SaveChangesAsync(token);
        await tx.CommitAsync(token);
    }

    public async Task StopAsync(CancellationToken token)
    {
        Task workers;
        lock (_courts)
        {
            _stopping = true;
            foreach (var queue in _courts.Values) queue.Items.Writer.TryComplete();
            workers = Task.WhenAll(_courts.Values.Select(queue => queue.Worker));
        }
        if (await Task.WhenAny(workers, Task.Delay(TimeSpan.FromSeconds(3), token)) != workers)
            _stop.Cancel();
        try { await workers.WaitAsync(token); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested || token.IsCancellationRequested) { }
    }

    public void Dispose()
    {
        _stop.Cancel();
    }
}
