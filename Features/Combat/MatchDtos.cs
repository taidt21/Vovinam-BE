namespace VovinamApi.DTOs;

public class MatchDto
{
    public Guid Id { get; set; }
    public Guid EventId { get; set; }
    public Guid? AthleteRedId { get; set; }
    public Guid? AthleteBlueId { get; set; }
    public Guid? NextMatchId { get; set; }
    public string? NextMatchSlot { get; set; }
    public string Vong { get; set; } = string.Empty;
    public string TrangThai { get; set; } = "cho_thi";
    public string? LyDoKetThuc { get; set; }
    public Guid? NguoiThangId { get; set; }
    public string? CourtId { get; set; }
}
// NguoiThangId null khi cả hai VĐV cùng bị loại hoặc bỏ cuộc.
public record FinishMatchDto(Guid? NguoiThangId, string LyDoKetThuc, string? CourtId,
    string? MatchRunId, long? ExpectedUpdatedAt);

// null cho cả hai giá trị mới chỉ có nghĩa là đấu lại nếu Action là "replay".
public record ReviseMatchResultDto(
    string Action, Guid? ExpectedWinnerId, string? ExpectedReason,
    Guid? WinnerId, string? Reason);

public class MatchUpsertDto
{
    public Guid Id { get; set; } // sinh sẵn ở frontend lúc bốc thăm, giữ nguyên để nextMatchId trỏ đúng
    public Guid? AthleteRedId { get; set; }
    public Guid? AthleteBlueId { get; set; }
    public Guid? NextMatchId { get; set; }
    public string? NextMatchSlot { get; set; }
    public string Vong { get; set; } = string.Empty;
    public string TrangThai { get; set; } = "cho_thi";
    public string? LyDoKetThuc { get; set; }
    public Guid? NguoiThangId { get; set; }
    public string? CourtId { get; set; }
}
