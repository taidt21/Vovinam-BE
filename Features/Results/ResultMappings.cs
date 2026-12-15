using VovinamApi.DTOs;
using VovinamApi.Models;

namespace VovinamApi.Services.Results;

internal static class ResultMappings
{
    internal static MatchDto ToDto(Match m) => new()
    {
        Id = m.Id,
        EventId = m.EventId,
        AthleteRedId = m.AthleteRedId,
        AthleteBlueId = m.AthleteBlueId,
        NextMatchId = m.NextMatchId,
        NextMatchSlot = m.NextMatchSlot,
        Vong = m.Vong,
        TrangThai = m.TrangThai,
        LyDoKetThuc = m.LyDoKetThuc,
        NguoiThangId = m.NguoiThangId,
        CourtId = m.CourtId,
    };

    internal static QuyenJudgeScoreDto ToDto(QuyenJudgeScore s) => new()
    {
        Id = s.Id,
        EventId = s.EventId,
        AthleteId = s.AthleteId,
        TeamId = s.TeamId,
        GiamKhaoId = s.GiamKhaoId,
        TenGiamKhao = s.TenGiamKhao,
        Diem = s.Diem,
        ChiTietJson = s.ChiTietJson,
        CapNhatLuc = s.CapNhatLuc,
    };

    internal static IEnumerable<QuyenJudgeScoreDto> LatestScores(List<QuyenJudgeScore> scores)
    {
        // Bản cũ có thể có nhiều phiếu của một giám định. Giữ phiếu mới
        // nhất khi đọc để tính điểm; các dòng lịch sử vẫn nằm trong DB.
        var latest = scores.Where(s => !string.IsNullOrWhiteSpace(s.GiamKhaoId))
            .GroupBy(s => new { s.EventId, s.AthleteId, s.TeamId, s.GiamKhaoId })
            .Select(g => g.OrderByDescending(s => s.CapNhatLuc).ThenByDescending(s => s.Id).First());
        return latest.Select(ToDto);
    }
}
