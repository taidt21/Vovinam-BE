using System.Text.Json.Nodes;
using VovinamApi.DTOs;
using VovinamApi.Hubs;
using VovinamApi.Models;

namespace VovinamApi.Services;

internal static class MatchResultRules
{
    // Giống LY_DO_OPTIONS ở giao diện. Lý do lạ sẽ hiện nguyên mã trên màn hình và file kết quả.
    private static readonly HashSet<string> Reasons =
    [
        "thang_diem", "diem_vang", "boc_tham", "can_hang_can", "bo_cuoc", "xu_thua_canh_cao",
        "cach_biet_10_diem", "khong_tro_lai_sau_y_te", "qua_so_lan_goi_y_te",
    ];

    // Không có người thắng khi và chỉ khi cả hai VĐV cùng bị loại hoặc bỏ cuộc.
    internal static string? ResultError(Guid? winner, string? reason) =>
        reason == BracketAdvance.BothOut
            ? winner == null ? null : "Cả hai VĐV cùng bị loại hoặc bỏ cuộc thì không có người thắng."
        : winner == null || winner == Guid.Empty || string.IsNullOrWhiteSpace(reason)
            ? "Cần chọn VĐV thắng và lý do kết thúc."
        : Reasons.Contains(reason) ? null : "Lý do kết thúc không hợp lệ.";

    // Chỉ gọi sau khi đã khóa sân và lưu hết các phiếu đang chờ.
    internal static string? ValidateFinish(Match match, FinishMatchDto dto, JsonNode? live)
    {
        if (live == null || (string?)live["matchId"] != match.Id.ToString()
            || (string?)live["trangThai"] != "da_ket_thuc"
            || (string?)live["matchRunId"] != dto.MatchRunId
            || dto.ExpectedUpdatedAt == null || (long?)live["capNhatLuc"] != dto.ExpectedUpdatedAt)
            return "Trận chưa kết thúc hoặc trạng thái sân đã đổi. Hãy kiểm tra lại trước khi chốt.";

        var side = dto.NguoiThangId == null ? null : match.AthleteRedId == dto.NguoiThangId ? "do" : "xanh";
        if ((string?)live["nguoiThang"] != side || ((string?)live["lyDoKetThuc"] ?? "thang_diem") != dto.LyDoKetThuc)
            return "Người thắng hoặc lý do kết thúc khác với kết quả trên sân.";
        var open = live[MatchHub.OpenScore];
        if (open != null && Math.Max((long?)open["do"] ?? 0, (long?)open["xanh"] ?? 0)
            >= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            return "Đang nhận phiếu bổ sung. Hãy đợi hết thời gian đồng thuận rồi chốt.";
        if (dto.LyDoKetThuc == "cach_biet_10_diem")
        {
            var gap = CombatClock.Number(live["diemChinhThucDo"]) - CombatClock.Number(live["diemChinhThucXanh"]);
            if ((side == "do" ? gap : -gap) < 10) return "Chưa đủ cách biệt 10 điểm để chốt trận.";
        }
        return null;
    }

    internal static string? ValidateRevision(ReviseMatchResultDto dto)
    {
        if (dto.Action is not ("edit" or "replay"))
            return "Thao tác sửa kết quả không hợp lệ.";
        if (dto.Action == "replay" && (dto.WinnerId.HasValue || dto.Reason != null))
            return "Yêu cầu đấu lại không được kèm kết quả mới.";
        if (dto.Action == "replay") return null;
        return ResultError(dto.WinnerId, dto.Reason);
    }
}
