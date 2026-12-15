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
}
