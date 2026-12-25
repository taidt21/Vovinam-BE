using System.Text.Json.Nodes;

namespace VovinamApi.Services;

public partial class LiveCourtStateStore
{
    // Tính đúng "còn bao nhiêu giây" tại THỜI ĐIỂM GỌI HÀM NÀY — dùng
    // chung cho cả việc ghi log (Hiệp mấy - phút:giây) lẫn việc chặn bấm
    // đèn khi hết giờ. Chỉ "dang_thi"/"nghi_giua_hiep" mới cần trừ thời
    // gian đã trôi qua kể từ capNhatDongHoLuc; các trạng thái khác (tạm
    // dừng, chờ bắt đầu...) thì số đã lưu sẵn chính là đúng, không trừ gì
    // thêm — khớp đúng logic tinhThoiGianConLai() bên frontend.
    public double? ComputeRemainingSeconds(string courtId)
    {
        if (GetMatchState(courtId) is not { } state || state["thoiGianConLaiGiay"] == null
            || state["capNhatDongHoLuc"] == null) return null;
        return CombatClock.Remaining(state, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    internal IEnumerable<(string Court, JsonObject State)> LiveMatches() => _courts
        .Where(court => court.Value.MatchState is JsonObject)
        .Select(court => (court.Key, (JsonObject)court.Value.MatchState!));

    internal bool HasRunningClock() => _courts.Values.Any(court =>
        (string?)court.MatchState?["trangThai"] is "dang_thi" or "y_te"
        || (string?)court.QuyenState?["trangThai"] == "dang_thi");

    // Lần cuối tiến trình trước còn hoạt động. 0 nếu không rõ.
    internal long LastAlive { get; set; }
    private readonly long _startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    // Bản lưu của tiến trình trước dừng tại mốc LastAlive, hoặc lần ghi cuối nếu mới hơn.
    // Bản lưu của chính tiến trình này (trận vừa chuyển sân) thì đồng hồ vẫn chạy tới bây giờ.
    internal long StoppedAt(JsonNode state, long now)
    {
        var savedAt = (long)CombatClock.Number(state["capNhatLuc"]);
        return savedAt >= _startedAt ? now : Math.Min(now, Math.Max(LastAlive, savedAt));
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
            var totalSeconds = (int)Math.Ceiling(currentRemaining.Value);
            var mm = totalSeconds / 60;
            var ss = totalSeconds % 60;
            return $"Hiệp {hiep} - {mm:D2}:{ss:D2}";
        }
        catch
        {
            return null;
        }
    }
}
