using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using VovinamApi.Data;

namespace VovinamApi.Services;

// Tự gửi kết quả hiện tại lên web mỗi khi có thay đổi. Mất internet thì tự thử lại, việc chấm điểm không phải chờ.
// Mỗi lần gửi toàn bộ kết quả, nên dù lỡ vài lần gửi hay sửa lại kết quả cũ thì lần gửi sau web vẫn đúng.
public sealed class WebResultsPublisher(IServiceScopeFactory scopes, ILogger<WebResultsPublisher> logger) : BackgroundService
{
    internal sealed record State(string? Host, Guid? TournamentId, DateTimeOffset? SentAt, string? Problem,
        DateTimeOffset? ProblemSince, string? Page);

    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(60), Retry = TimeSpan.FromSeconds(15), Gather = TimeSpan.FromSeconds(2);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly Channel<bool> _changes = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly WebResultsClient _web = new();
    private readonly object _sync = new();
    private WebResultsLink? _link = WebResultsLink.Read();
    private string? _sent;
    private long _revision;
    private State _state = new(null, null, null, null, null, null);

    internal void Changed() => _changes.Writer.TryWrite(true);

    internal State Current
    {
        get { lock (_sync) return _state with { Host = _link?.Url.Host, TournamentId = _link?.TournamentId }; }
    }

    // Không truyền mã thì dùng lại mã đang lưu. Trả về false nếu mã sai hoặc chưa có mã.
    internal bool Enable(Guid tournamentId, string? code)
    {
        lock (_sync)
        {
            var link = string.IsNullOrWhiteSpace(code) ? _link : WebResultsLink.Parse(code);
            if (link is null) return false;
            Save(link with { TournamentId = tournamentId, Source = Guid.NewGuid(), TakeOver = true });
            _sent = null;
            _state = new(null, null, null, null, null, null);
        }
        Changed();
        return true;
    }

    internal void Disable()
    {
        lock (_sync)
        {
            if (_link is not null) Save(_link with { TournamentId = null });
            _state = _state with { Problem = null, ProblemSince = null };
        }
    }

    internal void SendAgain()
    {
        lock (_sync) _sent = null;
        Changed();
    }

    // Tệp có cùng nội dung và chữ ký như khi tự gửi, để đưa lên web bằng tay lúc máy chủ không có internet.
    internal async Task<string?> FileAsync(ApplicationDbContext db, CancellationToken token)
    {
        if (await WebResultsSnapshot.ReadAsync(db, token) is not var (_, results)) return null;
        lock (_sync) return _link is null ? null : Envelope(_link, JsonSerializer.Serialize(results, Json));
    }

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        await Task.Yield(); // Lần đọc đầu tiên không làm chậm lúc mở phần mềm.
        while (!token.IsCancellationRequested)
        {
            var delivered = false;
            try { delivered = await SendIfChangedAsync(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            // Lỗi ở đây không được làm dừng máy chủ đang điều hành giải.
            catch (Exception ex) { Fail(null, "Chưa gửi được kết quả lên web, xem nhật ký trong thư mục logs.", ex); }
            await WaitAsync(delivered ? Idle : Retry, token);
        }
    }

    // Có thay đổi thì chạy ngay. Hết giờ chờ thì tự kiểm tra lại, phòng khi có thay đổi mà không được báo.
    private async Task WaitAsync(TimeSpan time, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(time);
        try
        {
            await _changes.Reader.ReadAsync(limit.Token);
            // Chốt một trận phát nhiều thông báo liền nhau, gộp thành một lần gửi.
            await Task.Delay(Gather, token);
            _changes.Reader.TryRead(out _);
        }
        catch (OperationCanceledException) { }
    }

    // Trả về false khi còn kết quả chưa lên được web.
    private async Task<bool> SendIfChangedAsync(CancellationToken token)
    {
        WebResultsLink? link;
        string? sent;
        lock (_sync) (link, sent) = (_link, _sent);
        if (link?.TournamentId is null) return true;

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        if (await WebResultsSnapshot.ReadAsync(db, token) is not var (tournamentId, results)
            || tournamentId != link.TournamentId) return true;
        var json = JsonSerializer.Serialize(results, Json);
        if (json == sent) return true;

        var reply = await SendAsync(link, json, token);
        // Đồng hồ máy này chậm hơn lần gửi trước, ví dụ vừa đổi máy: dùng tiếp số hiệu của web.
        if (reply.Code == "vs_cu_hon")
        {
            lock (_sync) _revision = Math.Max(_revision, reply.Revision);
            reply = await SendAsync(link, json, token);
        }
        if (reply.Code is not null) return Fail(link, reply.Message, turnOff: reply.Code == "vs_may_khac");

        lock (_sync)
        {
            if (_link != link) return true; // BTC vừa tắt hoặc đổi mã trong lúc đang gửi.
            if (_state.ProblemSince is not null) logger.LogInformation("Đã gửi lại được kết quả lên web");
            _sent = json;
            _state = new(null, null, DateTimeOffset.UtcNow, null, null, reply.Page);
            if (link.TakeOver) Save(link with { TakeOver = false });
        }
        return true;
    }

    private Task<WebResultsClient.Reply> SendAsync(WebResultsLink link, string json, CancellationToken token)
    {
        string body;
        lock (_sync) body = Envelope(link, json);
        return _web.SendAsync(link.Url, body, token);
    }

    // Số hiệu luôn tăng và cũng là thời điểm gửi, để web bỏ qua gói cũ đến muộn.
    private string Envelope(WebResultsLink link, string results)
    {
        _revision = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), _revision + 1);
        var data = $$"""{"nguon":"{{link.Source}}","moiBat":{{(link.TakeOver ? "true" : "false")}},"soHieu":{{_revision}},"ketQua":{{results}}}""";
        var signature = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(link.Key), Encoding.UTF8.GetBytes(data)));
        return JsonSerializer.Serialize(new { duLieu = data, chuKy = signature.ToLowerInvariant() }, Json);
    }

    private bool Fail(WebResultsLink? link, string problem, Exception? error = null, bool turnOff = false)
    {
        lock (_sync)
        {
            if (link is not null && _link != link) return true;
            // Mất mạng cả buổi chỉ ghi nhật ký một lần.
            if (_state.Problem != problem) logger.LogWarning(error, "Chưa gửi được kết quả lên web: {Problem}", problem);
            _state = _state with { Problem = problem, ProblemSince = _state.ProblemSince ?? DateTimeOffset.UtcNow };
            if (turnOff && link is not null) Save(link with { TournamentId = null });
        }
        return false;
    }

    private void Save(WebResultsLink link)
    {
        link.Write();
        _link = link;
    }
}
