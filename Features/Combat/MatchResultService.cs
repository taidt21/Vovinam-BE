using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;
using VovinamApi.DTOs;
using VovinamApi.Hubs;
using VovinamApi.Services.Results;

namespace VovinamApi.Services;

public sealed class MatchResultService(ApplicationDbContext db, LiveCourtStateStore store, IHubContext<MatchHub> hub)
{
    internal async Task<CommandResult<MatchDto>> Finish(Guid id, FinishMatchDto dto)
    {
        if (dto.CourtId is not string courtId) return await FinishCore(id, dto);
        CommandResult<MatchDto>? result = null;
        try
        {
            await store.WithCourtLockAsync(courtId, async () =>
            {
                result = await FinishCore(id, dto);
            });
        }
        catch (HubException ex)
        {
            return CommandResult<MatchDto>.Conflict(ex.Message);
        }
        return result!;
    }

    private async Task<CommandResult<MatchDto>> FinishCore(Guid id, FinishMatchDto dto)
    {
        if (dto.NguoiThangId == Guid.Empty || string.IsNullOrWhiteSpace(dto.LyDoKetThuc))
            return CommandResult<MatchDto>.Invalid("Cần chọn VĐV thắng và lý do kết thúc.");

        // Giữ thứ tự cập nhật nhánh đấu trước khi đọc cả hai trận, kể cả khi hai sân
        // chốt hai trận khác nhau cùng đưa người thắng vào một trận kế tiếp.
        await using var tx = await db.BeginCompetitionChangeAsync();
        var match = await db.Matches.FindAsync(id);
        if (match is null) return CommandResult<MatchDto>.Missing();

        if (match.TrangThai == "da_hoan_thanh")
        {
            if (match.NguoiThangId == dto.NguoiThangId && match.LyDoKetThuc == dto.LyDoKetThuc)
                return CommandResult<MatchDto>.Success(ResultMappings.ToDto(match));
            return CommandResult<MatchDto>.Conflict("Trận đã được chốt với kết quả khác. Hãy kiểm tra lại.");
        }

        if (match.CourtId != dto.CourtId)
            return CommandResult<MatchDto>.Conflict("Trận đã đổi sân. Hãy kiểm tra lại trước khi chốt.");
        if (dto.NguoiThangId != match.AthleteRedId && dto.NguoiThangId != match.AthleteBlueId)
            return CommandResult<MatchDto>.Conflict("VĐV đã chọn không thuộc trận hiện tại.");
        if (dto.CourtId is string court &&
            MatchResultRules.ValidateFinish(match, dto, store.GetMatchState(court)) is string error)
            return CommandResult<MatchDto>.Conflict(error);
        if (dto.CourtId == null && (match.TrangThai != "cho_thi" || dto.MatchRunId != null || dto.ExpectedUpdatedAt != null))
            return CommandResult<MatchDto>.Conflict("Chỉ được chốt nhanh trận đang chờ thi.");

        if (match.NextMatchId is Guid nextId)
        {
            var next = await db.Matches.FindAsync(nextId);
            if (!MatchResultRules.IsSuccessor(match, next))
                return CommandResult<MatchDto>.Conflict("Liên kết sang vòng kế tiếp không hợp lệ.");

            var isRed = match.NextMatchSlot == "do";
            var slot = isRed ? next.AthleteRedId : next.AthleteBlueId;
            if (slot != dto.NguoiThangId)
            {
                if (slot.HasValue || next.TrangThai != "cho_thi")
                    return CommandResult<MatchDto>.Conflict("Ô thi đấu vòng kế tiếp đã thay đổi. Hãy kiểm tra sơ đồ.");
                if (isRed) next.AthleteRedId = dto.NguoiThangId;
                else next.AthleteBlueId = dto.NguoiThangId;
            }
        }

        match.TrangThai = "da_hoan_thanh";
        match.NguoiThangId = dto.NguoiThangId;
        match.LyDoKetThuc = dto.LyDoKetThuc;
        match.CourtId = null;
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        // Giữ bản lưu để xem lại. Máy thư ký có thể mất mạng ngay sau commit.
        if (dto.CourtId is string courtId && (string?)store.GetMatchState(courtId)?["matchId"] == id.ToString())
        {
            store.ClearMatchState(courtId);
            await hub.Clients.Group(MatchHub.GroupName(courtId)).SendAsync("MatchStateCleared", courtId);
        }
        await hub.Clients.All.SendAsync("MatchesChanged");
        return CommandResult<MatchDto>.Success(ResultMappings.ToDto(match));
    }

    internal async Task<CommandResult<Revision>> Revise(Guid id, ReviseMatchResultDto dto)
    {
        var error = MatchResultRules.ValidateRevision(dto);
        if (error != null) return CommandResult<Revision>.Invalid(error);
        var replay = dto.Action == "replay";

        await using var tx = await db.BeginCompetitionChangeAsync();
        var match = await db.Matches.FindAsync(id);
        if (match is null) return CommandResult<Revision>.Missing();

        if (replay && match.TrangThai == "cho_thi" && match.CourtId == null
            && match.NguoiThangId == null && match.LyDoKetThuc == null)
            return CommandResult<Revision>.Success(new(false, null));
        if (match.TrangThai != "da_hoan_thanh")
            return CommandResult<Revision>.Conflict("Trận không còn ở trạng thái đã kết thúc.");
        if (!replay && dto.WinnerId != match.AthleteRedId && dto.WinnerId != match.AthleteBlueId)
            return CommandResult<Revision>.Conflict("VĐV thắng phải thuộc trận đang sửa.");
        if (!replay && match.NguoiThangId == dto.WinnerId && match.LyDoKetThuc == dto.Reason)
            return CommandResult<Revision>.Success(new(false, null));
        if (match.NguoiThangId != dto.ExpectedWinnerId || match.LyDoKetThuc != dto.ExpectedReason)
            return CommandResult<Revision>.Conflict("Máy khác đã sửa kết quả. Hãy kiểm tra lại trước khi xác nhận.");

        if (match.NguoiThangId != dto.WinnerId && match.NextMatchId is Guid nextId)
        {
            var next = await db.Matches.FindAsync(nextId);
            if (!MatchResultRules.IsSuccessor(match, next))
                return CommandResult<Revision>.Conflict("Liên kết sang vòng kế tiếp không hợp lệ.");

            var red = match.NextMatchSlot == "do";
            var occupant = red ? next.AthleteRedId : next.AthleteBlueId;
            if (next.TrangThai != "cho_thi")
            {
                if (occupant != dto.WinnerId)
                    return CommandResult<Revision>.Conflict("Vòng kế tiếp đã bắt đầu. Không thể đổi người thi đấu. Hãy xử lý vòng sau trước.");
            }
            else if (occupant != dto.WinnerId)
            {
                if (occupant.HasValue && occupant != match.NguoiThangId)
                    return CommandResult<Revision>.Conflict("Suất vào vòng sau đang thuộc một VĐV khác. Hãy kiểm tra sơ đồ.");
                if (red) next.AthleteRedId = dto.WinnerId;
                else next.AthleteBlueId = dto.WinnerId;
            }
        }

        var winnerChanged = match.NguoiThangId != dto.WinnerId;
        match.NguoiThangId = dto.WinnerId;
        match.LyDoKetThuc = dto.Reason;
        if (replay)
        {
            match.TrangThai = "cho_thi";
            match.CourtId = null;
        }
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return CommandResult<Revision>.Success(new(true, winnerChanged ? match.EventId : null));
    }

    internal record Revision(bool Changed, Guid? SummaryToClear);
}
