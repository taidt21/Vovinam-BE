using VovinamApi.DTOs;
using VovinamApi.Models;

namespace VovinamApi.Services;

internal static class MatchResultRules
{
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
