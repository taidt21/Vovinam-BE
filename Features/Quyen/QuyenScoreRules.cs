using System.Text.Json.Nodes;
using VovinamApi.DTOs;

namespace VovinamApi.Services;

internal static class QuyenScoreRules
{
    internal static string? CheckTurn(JsonObject? live, QuyenJudgeScoreUpsertDto dto, long nowMs)
    {
        // Sau khi bốc thăm lại, cùng VĐV và nội dung vẫn là hai lượt khác nhau.
        Guid? orderId = Guid.TryParse((string?)live?["orderId"], out var order) ? order : null;
        if (live is null || orderId != dto.OrderId || (long?)live["replayOf"] != dto.ReplayOf
            || (string?)live["trangThai"] == "cho_bat_dau")
            return "Lượt thi đã thay đổi. Hãy kiểm tra lại trước khi gửi điểm.";
        var status = (string?)live["trangThai"];
        var elapsed = (double?)live["thoiGianDaTroiGiay"] ?? 0;
        if (status == "dang_thi" && (double?)live["capNhatDongHoLuc"] is double started)
            elapsed += Math.Max(0, (nowMs - started) / 1000);
        if (status != "da_ket_thuc" && (status is not ("dang_thi" or "tam_dung") || elapsed < 30))
            return "Lượt thi chưa đủ 30 giây để gửi điểm.";
        return null;
    }
}
