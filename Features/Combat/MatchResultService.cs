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
        if (MatchResultRules.ResultError(dto.NguoiThangId, dto.LyDoKetThuc) is string resultError)
            return CommandResult<MatchDto>.Invalid(resultError);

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
        if (match.AthleteRedId == null || match.AthleteBlueId == null)
            return CommandResult<MatchDto>.Conflict("Trận chưa đủ hai VĐV nên chưa thể chốt kết quả.");
        if (dto.NguoiThangId.HasValue && dto.NguoiThangId != match.AthleteRedId && dto.NguoiThangId != match.AthleteBlueId)
            return CommandResult<MatchDto>.Conflict("VĐV đã chọn không thuộc trận hiện tại.");
        if (dto.CourtId is string court &&
            MatchResultRules.ValidateFinish(match, dto, store.GetMatchState(court)) is string error)
            return CommandResult<MatchDto>.Conflict(error);
        if (dto.CourtId == null && (match.TrangThai != "cho_thi" || dto.MatchRunId != null || dto.ExpectedUpdatedAt != null))
            return CommandResult<MatchDto>.Conflict("Chỉ được chốt nhanh trận đang chờ thi.");

        match.TrangThai = "da_hoan_thanh";
        match.NguoiThangId = dto.NguoiThangId;
        match.LyDoKetThuc = dto.LyDoKetThuc;
        match.CourtId = null;
        if (await db.AdvanceAsync(match) is string nextError) return CommandResult<MatchDto>.Conflict(nextError);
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
        if (match.LyDoKetThuc == BracketAdvance.NoOpponent)
            return CommandResult<Revision>.Conflict("Trận này tự xong vì vòng trước không có người thắng. Hãy sửa kết quả vòng trước.");
        if (dto.WinnerId.HasValue && dto.WinnerId != match.AthleteRedId && dto.WinnerId != match.AthleteBlueId)
            return CommandResult<Revision>.Conflict("VĐV thắng phải thuộc trận đang sửa.");
        if (!replay && match.NguoiThangId == dto.WinnerId && match.LyDoKetThuc == dto.Reason)
            return CommandResult<Revision>.Success(new(false, null));
        if (match.NguoiThangId != dto.ExpectedWinnerId || match.LyDoKetThuc != dto.ExpectedReason)
            return CommandResult<Revision>.Conflict("Máy khác đã sửa kết quả. Hãy kiểm tra lại trước khi xác nhận.");

        var winnerChanged = replay || match.NguoiThangId != dto.WinnerId;
        // Người thắng mới đã đứng sẵn ở vòng sau thì không cần rút suất, kể cả khi vòng sau đã thi.
        var moved = winnerChanged
            && (dto.WinnerId == null || await db.NextOccupantAsync(match) != dto.WinnerId);
        if (moved && await db.RetractAsync(match) is string retractError)
            return CommandResult<Revision>.Conflict(retractError);

        match.NguoiThangId = dto.WinnerId;
        match.LyDoKetThuc = dto.Reason;
        if (replay)
        {
            match.TrangThai = "cho_thi";
            match.CourtId = null;
        }
        else if (moved && await db.AdvanceAsync(match) is string advanceError)
            return CommandResult<Revision>.Conflict(advanceError);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return CommandResult<Revision>.Success(new(true, winnerChanged ? match.EventId : null));
    }

    internal record Revision(bool Changed, Guid? SummaryToClear);
}
