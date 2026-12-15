using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using VovinamApi.DTOs;
using VovinamApi.Hubs;
using VovinamApi.Models;
using VovinamApi.Services;
using VovinamApi.Services.Results;

namespace VovinamApi.Controllers;

public partial class MatchesController
{
    [Authorize(Roles = "Admin,BanThuKy")]
    [HttpPut("{id:guid}/finish")]
    public async Task<ActionResult<MatchDto>> Finish(Guid id, FinishMatchDto dto,
        [FromServices] LiveCourtStateStore store)
    {
        if (dto.CourtId is not string courtId) return await FinishCore(id, dto, store);
        ActionResult<MatchDto> result = Conflict();
        await store.WithCourtLockAsync(courtId, async () =>
        {
            result = await FinishCore(id, dto, store);
        });
        return result;
    }

    private async Task<ActionResult<MatchDto>> FinishCore(Guid id, FinishMatchDto dto, LiveCourtStateStore store)
    {
        if (dto.NguoiThangId == Guid.Empty || string.IsNullOrWhiteSpace(dto.LyDoKetThuc))
            return BadRequest("Cần chọn VĐV thắng và lý do kết thúc.");

        // Lấy khóa ghi SQLite trước khi đọc cả hai trận, kể cả khi hai sân
        // chốt hai trận khác nhau cùng đưa người thắng vào một trận kế tiếp.
        await using var tx = await _db.Database.BeginTransactionAsync();
        var match = await _db.Matches.FindAsync(id);
        if (match is null) return NotFound();

        if (match.TrangThai == "da_hoan_thanh")
        {
            if (match.NguoiThangId == dto.NguoiThangId && match.LyDoKetThuc == dto.LyDoKetThuc)
                return Ok(ResultMappings.ToDto(match));
            return Conflict("Trận đã được chốt với kết quả khác. Hãy kiểm tra lại.");
        }

        if (match.CourtId != dto.CourtId)
            return Conflict("Trận đã đổi sân. Hãy kiểm tra lại trước khi chốt.");
        if (dto.NguoiThangId != match.AthleteRedId && dto.NguoiThangId != match.AthleteBlueId)
            return Conflict("VĐV đã chọn không thuộc trận hiện tại.");

        if (match.NextMatchId is Guid nextId)
        {
            var next = await _db.Matches.FindAsync(nextId);
            if (next is null || next.Id == id || next.EventId != match.EventId
                || match.NextMatchSlot is not ("do" or "xanh"))
                return Conflict("Liên kết sang vòng kế tiếp không hợp lệ.");

            var isRed = match.NextMatchSlot == "do";
            var slot = isRed ? next.AthleteRedId : next.AthleteBlueId;
            if (slot != dto.NguoiThangId)
            {
                if (slot.HasValue || next.TrangThai != "cho_thi")
                    return Conflict("Ô thi đấu vòng kế tiếp đã thay đổi. Hãy kiểm tra sơ đồ.");
                if (isRed) next.AthleteRedId = dto.NguoiThangId;
                else next.AthleteBlueId = dto.NguoiThangId;
            }
        }

        match.TrangThai = "da_hoan_thanh";
        match.NguoiThangId = dto.NguoiThangId;
        match.LyDoKetThuc = dto.LyDoKetThuc;
        match.CourtId = null;
        await _db.SaveChangesAsync();
        await tx.CommitAsync();
        // Giữ bản lưu để xem lại. Máy thư ký có thể mất mạng ngay sau commit.
        if (dto.CourtId is string courtId && (string?)store.GetMatchState(courtId)?["matchId"] == id.ToString())
        {
            store.ClearMatchState(courtId);
            await _hub.Clients.Group(MatchHub.GroupName(courtId)).SendAsync("MatchStateCleared", courtId);
        }
        await _hub.Clients.All.SendAsync("MatchesChanged");
        return Ok(ResultMappings.ToDto(match));
    }

    [Authorize(Roles = "Admin,BanThuKy")]
    [HttpPut("{id:guid}/result-revision")]
    public async Task<IActionResult> ReviseResult(Guid id, ReviseMatchResultDto dto, [FromServices] LiveCourtStateStore store)
    {
        var replay = dto.Action == "replay";
        if (dto.Action is not ("edit" or "replay"))
            return BadRequest("Thao tác sửa kết quả không hợp lệ.");
        if (replay && (dto.WinnerId.HasValue || dto.Reason != null))
            return BadRequest("Yêu cầu đấu lại không được kèm kết quả mới.");
        if (!replay && (!dto.WinnerId.HasValue || string.IsNullOrWhiteSpace(dto.Reason)))
            return BadRequest("Cần chọn VĐV thắng và lý do kết thúc.");

        await using var tx = await _db.Database.BeginTransactionAsync();
        var match = await _db.Matches.FindAsync(id);
        if (match is null) return NotFound();

        if (replay && match.TrangThai == "cho_thi" && match.CourtId == null
            && match.NguoiThangId == null && match.LyDoKetThuc == null)
            return NoContent();
        if (match.TrangThai != "da_hoan_thanh")
            return Conflict("Trận không còn ở trạng thái đã kết thúc.");
        if (!replay && dto.WinnerId != match.AthleteRedId && dto.WinnerId != match.AthleteBlueId)
            return Conflict("VĐV thắng phải thuộc trận đang sửa.");
        if (!replay && match.NguoiThangId == dto.WinnerId && match.LyDoKetThuc == dto.Reason)
            return NoContent();
        if (match.NguoiThangId != dto.ExpectedWinnerId || match.LyDoKetThuc != dto.ExpectedReason)
            return Conflict("Máy khác đã sửa kết quả. Hãy kiểm tra lại trước khi xác nhận.");

        if (match.NguoiThangId != dto.WinnerId && match.NextMatchId is Guid nextId)
        {
            var next = await _db.Matches.FindAsync(nextId);
            if (next is null || next.Id == id || next.EventId != match.EventId
                || match.NextMatchSlot is not ("do" or "xanh"))
                return Conflict("Liên kết sang vòng kế tiếp không hợp lệ.");

            var red = match.NextMatchSlot == "do";
            var occupant = red ? next.AthleteRedId : next.AthleteBlueId;
            if (next.TrangThai != "cho_thi")
            {
                if (occupant != dto.WinnerId)
                    return Conflict("Vòng kế tiếp đã bắt đầu. Không thể đổi người thi đấu. Hãy xử lý vòng sau trước.");
            }
            else if (occupant != dto.WinnerId)
            {
                if (occupant.HasValue && occupant != match.NguoiThangId)
                    return Conflict("Suất vào vòng sau đang thuộc một VĐV khác. Hãy kiểm tra sơ đồ.");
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
        await _db.SaveChangesAsync();
        await tx.CommitAsync();
        if (winnerChanged) await ClearSummary(store, match.EventId);
        await _hub.Clients.All.SendAsync("MatchesChanged");
        return NoContent();
    }
}
