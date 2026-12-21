using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using System.Text.Json.Nodes;

namespace VovinamApi.Services;

public partial class LiveCourtStateStore
{
    public LiveCourtStateStore(PressJournal presses) => Presses = presses;
    internal PressJournal Presses { get; }
    internal PressRules Rules { get; } = new();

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

    private readonly ConcurrentDictionary<string, CourtState> _courts = new();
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
        Rules.Clear();
        _courtLocks.Clear();
    }

    public Task WithCourtLockAsync(string courtId, Func<Task> action) =>
        WithLiveCourtLockAsync(courtId, async () =>
        {
            await Presses.FlushCourtAsync(courtId);
            await action();
        });

    // Chỉ bấm đèn và xem trạng thái được phép đi trước phần ghi SQLite.
    internal async Task WithLiveCourtLockAsync(string courtId, Func<Task> action)
    {
        var sem = _courtLocks.GetOrAdd(courtId, _ => new SemaphoreSlim(1, 1));
        await sem.WaitAsync();
        try
        {
            if (Presses.IsRecovering(courtId))
                throw new HubException("Sân đang khôi phục điểm. Vui lòng chờ đồng bộ xong.");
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
            pressStorageDelayed = Presses.IsDelayed(courtId),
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
}
