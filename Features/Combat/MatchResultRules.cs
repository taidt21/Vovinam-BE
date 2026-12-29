using System.Text.Json.Nodes;
using VovinamApi.DTOs;
using VovinamApi.Hubs;
using VovinamApi.Models;

namespace VovinamApi.Services;

internal static class MatchResultRules
{
    // Chỉ gọi sau khi đã khóa sân và lưu hết các phiếu đang chờ.
    internal static string? ValidateFinish(Match match, FinishMatchDto dto, JsonNode? live)
    {
        if (live == null || (string?)live["matchId"] != match.Id.ToString()
            || (string?)live["trangThai"] != "da_ket_thuc"
            || (string?)live["matchRunId"] != dto.MatchRunId
            || dto.ExpectedUpdatedAt == null || (long?)live["capNhatLuc"] != dto.ExpectedUpdatedAt)
            return "Trận chưa kết thúc hoặc trạng thái sân đã đổi. Hãy kiểm tra lại trước khi chốt.";

        var side = match.AthleteRedId == dto.NguoiThangId ? "do" : "xanh";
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
        if (dto.Action != "replay" && (!dto.WinnerId.HasValue || string.IsNullOrWhiteSpace(dto.Reason)))
            return "Cần chọn VĐV thắng và lý do kết thúc.";
        return null;
    }

    internal static bool IsSuccessor(Match match, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] Match? next) =>
        next != null && next.Id != match.Id && next.EventId == match.EventId
        && match.NextMatchSlot is "do" or "xanh";
}
