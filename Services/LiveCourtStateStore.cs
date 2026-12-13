using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace VovinamApi.Services;

public class LiveCourtStateStore
{
    public class CourtState
    {
        public JsonNode? MatchState { get; set; }
        public JsonNode? QuyenState { get; set; }
        // State hiển thị tổng kết của nội dung vừa hoàn tất. Chỉ lưu RAM để
        // đồng bộ BTK + màn hình công khai, không thay đổi kết quả trong DB.
        public JsonNode? EventSummary { get; set; }
        public long EventSummaryRevision { get; set; }
        public string? ActiveMode { get; set; } // "doi_khang" | "quyen" | null — tab BTK đang mở cho sân này
        // BTC bấm "X" gỡ trận/lượt đang chờ ở đúng 1 bên (đối kháng hoặc
        // quyền) — tạm ngưng tự động nhận trận/lượt kế tiếp cho ĐÚNG bên
        // đó, bên còn lại không ảnh hưởng.
        public bool DangNghiDoiKhang { get; set; }
        public bool DangNghiQuyen { get; set; }
        public ConcurrentDictionary<string, JsonNode> RefereeScores { get; } = new();
    }

    public class LogEntry
    {
        // Cần ID riêng để "hoàn tác" xoá được ĐÚNG dòng log tương ứng
        // (không phải xoá đại dòng cuối — log này DÙNG CHUNG cho cả đèn
        // giám định lẫn điều chỉnh tay của CẢ 2 bên, dòng cuối chưa chắc
        // đúng là dòng cần xoá nếu có sự kiện khác xen vào giữa).
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public DateTimeOffset Luc { get; set; }
        public string NoiDung { get; set; } = "";
        public string? MatchTimeLabel { get; set; } // "Hiệp 1 - 00:30" — null nếu không tính được

        // Trọng tài liên quan trực tiếp tới dòng này (VD người vừa bấm
        // đèn) — null với các dòng KHÔNG gắn với đúng 1 người cụ thể
        // (BTK điều chỉnh tay, hệ thống ghi điểm khi đủ đồng thuận...).
        // Dùng để lọc "chỉ hiện nhật ký của riêng mình" bên màn hình
        // trọng tài — so trực tiếp theo Id thay vì so tên (tên trùng
        // nhau vẫn có thể xảy ra, Id thì không).
        public string? GiamDinhId { get; set; }
    }

    private readonly ConcurrentDictionary<string, CourtState> _courts = new();
    private readonly ConcurrentDictionary<string, List<LogEntry>> _logs = new();
    private CourtState GetOrCreate(string courtId) => _courts.GetOrAdd(courtId, _ => new CourtState());

    // Khoá theo từng sân — dùng khi 1 thao tác cần đọc-sửa-ghi MatchState
    // (hoặc phát broadcast dựa trên state đó) mà không được để thao tác
    // khác trên ĐÚNG sân này chen vào giữa chừng. Ví dụ: 2 màu cùng đạt
    // đồng thuận gần như đồng thời trong PressLight — nếu không khoá, 2
    // task có thể cùng sửa chung 1 JsonNode cùng lúc, dễ lỗi/ném exception.
    // Sân khác nhau dùng khoá khác nhau, không ảnh hưởng lẫn nhau.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _courtLocks = new();

    // ResetAll gọi sau commit, khi không còn thao tác sân nào đang chạy.
    public void ClearTournament()
    {
        _courts.Clear();
        _logs.Clear();
        _pressWindows.Clear();
        _courtLocks.Clear();
    }

    public async Task WithCourtLockAsync(string courtId, Func<Task> action)
    {
        var sem = _courtLocks.GetOrAdd(courtId, _ => new SemaphoreSlim(1, 1));
        await sem.WaitAsync();
        try
        {
            await action();
        }
        finally
        {
            sem.Release();
        }
    }

    public object GetSnapshot(string courtId)
    {
        var s = GetOrCreate(courtId);
        JsonNode? eventSummary;
        long eventSummaryRevision;
        lock (s)
        {
            eventSummary = s.EventSummary;
            eventSummaryRevision = s.EventSummaryRevision;
        }
        return new
        {
            matchState = s.MatchState,
            quyenState = s.QuyenState,
            eventSummary,
            eventSummaryRevision,
            activeMode = s.ActiveMode,
            dangNghiDoiKhang = s.DangNghiDoiKhang,
            dangNghiQuyen = s.DangNghiQuyen,
            refereeScores = s.RefereeScores.Values.ToList(),
            log = GetLog(courtId),
        };
    }

    public void SetActiveMode(string courtId, string? mode) => GetOrCreate(courtId).ActiveMode = mode;
    public string? GetActiveMode(string courtId) => GetOrCreate(courtId).ActiveMode;

    public void SetDangNghiDoiKhang(string courtId, bool val) => GetOrCreate(courtId).DangNghiDoiKhang = val;
    public bool GetDangNghiDoiKhang(string courtId) => GetOrCreate(courtId).DangNghiDoiKhang;
    public void SetDangNghiQuyen(string courtId, bool val) => GetOrCreate(courtId).DangNghiQuyen = val;
    public bool GetDangNghiQuyen(string courtId) => GetOrCreate(courtId).DangNghiQuyen;

    public void SetMatchState(string courtId, JsonNode matchState)
    {
        var s = GetOrCreate(courtId);
        s.MatchState = matchState;
        s.QuyenState = null; // 1 sân không thể vừa đối kháng vừa quyền cùng lúc
    }
    public JsonNode? GetMatchState(string courtId) => GetOrCreate(courtId).MatchState;

    // Trạng thái sống của quyền — TÁCH RIÊNG khỏi MatchState (đối kháng),
    // vì 1 khu vực có thể lần lượt dùng cho cả 2 mục đích khác nhau tuỳ
    // lịch, không nên lẫn vào chung 1 chỗ.
    public void SetQuyenState(string courtId, JsonNode quyenState)
    {
        var s = GetOrCreate(courtId);
        s.QuyenState = quyenState;
        s.MatchState = null; // ditto — ngược lại
    }
    public JsonNode? GetQuyenState(string courtId) => GetOrCreate(courtId).QuyenState;
    public void ClearQuyenState(string courtId) => GetOrCreate(courtId).QuyenState = null;

    public long SetEventSummary(string courtId, JsonNode summary)
    {
        var s = GetOrCreate(courtId);
        lock (s)
        {
            s.EventSummary = summary;
            return ++s.EventSummaryRevision;
        }
    }

    public JsonNode? GetEventSummary(string courtId)
    {
        var s = GetOrCreate(courtId);
        lock (s) return s.EventSummary;
    }

    public IEnumerable<(string CourtId, long Revision)> ClearSummariesForEvent(Guid eventId)
    {
        foreach (var (courtId, state) in _courts)
        {
            long revision;
            lock (state)
            {
                if (!Guid.TryParse(state.EventSummary?["eventId"]?.ToString(), out var id) || id != eventId) continue;
                state.EventSummary = null;
                revision = ++state.EventSummaryRevision;
            }
            yield return (courtId, revision);
        }
    }

    public long ClearEventSummary(string courtId)
    {
        var s = GetOrCreate(courtId);
        lock (s)
        {
            s.EventSummary = null;
            return ++s.EventSummaryRevision;
        }
    }

    public void ClearMatchState(string courtId)
    {
        var s = GetOrCreate(courtId);
        s.MatchState = null;
        s.RefereeScores.Clear();
        _pressWindows.Keys.Where(k => k.StartsWith(courtId + "::")).ToList()
            .ForEach(k => _pressWindows.TryRemove(k, out _));
        _logs.TryRemove(courtId, out _);
    }

    public void SetRefereeScore(string courtId, string giamDinhId, JsonNode score) =>
        GetOrCreate(courtId).RefereeScores[giamDinhId] = score;
    public void RemoveRefereeScore(string courtId, string giamDinhId) =>
        GetOrCreate(courtId).RefereeScores.TryRemove(giamDinhId, out _);

    // ===== Log thời gian thực =====
    public List<LogEntry> GetLog(string courtId) => _logs.GetOrAdd(courtId, _ => new List<LogEntry>());

    public LogEntry AddLog(string courtId, string noiDung, string? giamDinhId = null, string? matchTimeLabel = null)
    {
        var entry = new LogEntry
        {
            Luc = DateTimeOffset.UtcNow,
            NoiDung = noiDung,
            // Ưu tiên nhãn client tự tính gửi lên (đáng tin hơn — client
            // luôn có sẵn state đầy đủ ngay lúc đó). Chỉ tự tính lại ở
            // đây nếu client không gửi kèm (tương thích ngược, phòng có
            // lời gọi cũ nào chưa cập nhật).
            MatchTimeLabel = matchTimeLabel ?? ComputeMatchTimeLabel(courtId),
            GiamDinhId = giamDinhId,
        };
        AppendLog(courtId, entry);
        return entry;
    }

    public void AppendLog(string courtId, LogEntry entry)
    {
        var log = _logs.GetOrAdd(courtId, _ => new List<LogEntry>());
        lock (log)
        {
            log.Add(entry);
            if (log.Count > 300) log.RemoveAt(0); // chặn phình vô hạn nếu quên clear giữa các trận
        }
    }

    // Xoá đúng 1 dòng log theo Id — dùng cho "hoàn tác" điều chỉnh điểm
    // tay: xoá hẳn dòng gốc thay vì thêm 1 dòng "hoàn tác" mới, để log
    // trông như chưa từng có thao tác đó. Trả về true nếu tìm thấy và
    // xoá được — false nếu Id không còn tồn tại (VD log đã bị dọn do
    // vượt 300 dòng, hoặc trận đã bị xoá/reset từ trước).
    public bool RemoveLog(string courtId, string id)
    {
        if (!_logs.TryGetValue(courtId, out var log)) return false;
        lock (log)
        {
            return log.RemoveAll(e => e.Id == id) > 0;
        }
    }

    // Tính đúng "còn bao nhiêu giây" tại THỜI ĐIỂM GỌI HÀM NÀY — dùng
    // chung cho cả việc ghi log (Hiệp mấy - phút:giây) lẫn việc chặn bấm
    // đèn khi hết giờ. Chỉ "dang_thi"/"nghi_giua_hiep" mới cần trừ thời
    // gian đã trôi qua kể từ capNhatDongHoLuc; các trạng thái khác (tạm
    // dừng, chờ bắt đầu...) thì số đã lưu sẵn chính là đúng, không trừ gì
    // thêm — khớp đúng logic tinhThoiGianConLai() bên frontend.
    public double? ComputeRemainingSeconds(string courtId)
    {
        if (!_courts.TryGetValue(courtId, out var state) || state.MatchState == null) return null;
        var ms = state.MatchState;

        var trangThaiNode = ms["trangThai"];
        var conLaiNode = ms["thoiGianConLaiGiay"];
        var capNhatNode = ms["capNhatDongHoLuc"];
        if (trangThaiNode == null || conLaiNode == null || capNhatNode == null) return null;

        try
        {
            var trangThai = trangThaiNode.GetValue<string>();
            var conLai = conLaiNode.GetValue<double>();
            var capNhat = capNhatNode.GetValue<double>();

            if (trangThai != "dang_thi" && trangThai != "nghi_giua_hiep") return conLai;

            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var elapsed = (nowMs - capNhat) / 1000.0;
            return Math.Max(0, conLai - elapsed);
        }
        catch
        {
            return null;
        }
    }

    // MM:SS ở đây là số giây CÒN LẠI — đúng số mà đồng hồ đếm ngược trên
    // màn hình đang hiện tại đúng thời điểm ghi log, không phải số giây
    // đã trôi từ đầu hiệp.
    private string? ComputeMatchTimeLabel(string courtId)
    {
        if (!_courts.TryGetValue(courtId, out var state) || state.MatchState == null) return null;
        var ms = state.MatchState;

        var hiepNode = ms["hiepHienTai"];
        if (hiepNode == null) return null;

        var currentRemaining = ComputeRemainingSeconds(courtId);
        if (currentRemaining == null) return null;

        try
        {
            var hiep = hiepNode.GetValue<int>();
            var totalSeconds = (int)Math.Round(currentRemaining.Value);
            var mm = totalSeconds / 60;
            var ss = totalSeconds % 60;
            return $"Hiệp {hiep} - {mm:D2}:{ss:D2}";
        }
        catch
        {
            return null;
        }
    }

    // ===== Bấm đèn đối kháng =====
    public sealed record JudgePress(Guid JudgeId, int Points, DateTimeOffset ReceivedAt);

    public sealed record PressWindow(string SessionId, IReadOnlyList<JudgePress> Votes)
    {
        // Với ba trọng tài riêng biệt, ít nhất hai phiếu +2 mới được tính hai điểm.
        public int Points => Votes.Count < 3 ? 0 : (Votes.Count(vote => vote.Points == 2) >= 2 ? 2 : 1);
    }

    private readonly ConcurrentDictionary<string, PressWindow> _pressWindows = new();

    // Hai bước này chỉ được gọi bên trong khóa sân. Phiếu cũ vẫn nguyên vẹn
    // nếu giao dịch lưu phiếu mới hoặc ghi điểm bị hủy.
    public PressWindow PreviewPress(string courtId, string color, string sessionId, JudgePress press, DateTimeOffset cutoff)
    {
        var votes = new List<JudgePress>(3);
        if (_pressWindows.TryGetValue($"{courtId}::{color}", out var previous) && previous.SessionId == sessionId)
            votes.AddRange(previous.Votes.Where(v => v.ReceivedAt >= cutoff && v.JudgeId != press.JudgeId));
        votes.Add(press);
        return new PressWindow(sessionId, votes);
    }

    public void CommitPress(string courtId, string color, PressWindow window)
    {
        var key = $"{courtId}::{color}";
        if (window.Points > 0) _pressWindows.TryRemove(key, out _);
        else _pressWindows[key] = window;
    }
}