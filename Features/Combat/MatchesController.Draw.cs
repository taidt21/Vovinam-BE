using Microsoft.AspNetCore.Authorization;
using VovinamApi.Data;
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
    // Thay TOÀN BỘ trận của 1 nội dung = bốc thăm — chỉ Admin (khớp đúng
    // nút "Bốc thăm" chỉ hiện cho Admin ở giao diện).
    [Authorize(Roles = "Admin")]
    [HttpPut("by-event/{eventId}")]
    public async Task<ActionResult<List<MatchDto>>> ReplaceForEvent(Guid eventId, List<MatchUpsertDto> matches, [FromServices] LiveCourtStateStore store)
    {
        var error = BracketValidator.Validate(matches);
        if (error != null) return BadRequest(error);

        await using var tx = await _db.BeginCompetitionChangeAsync();
        var old = await _db.Matches.Where(m => m.EventId == eventId).ToListAsync();
        if (old.Any(m => m.TrangThai == "dang_thi"))
            return Conflict("Hãy đóng trận đang mở trên sân trước khi bốc thăm lại.");
        _db.Matches.RemoveRange(old);

        var created = matches.Select(m => new Match
        {
            Id = m.Id,
            EventId = eventId,
            AthleteRedId = m.AthleteRedId,
            AthleteBlueId = m.AthleteBlueId,
            NextMatchId = m.NextMatchId,
            NextMatchSlot = m.NextMatchSlot,
            Vong = m.Vong,
            TrangThai = m.TrangThai,
            LyDoKetThuc = m.LyDoKetThuc,
            NguoiThangId = m.NguoiThangId,
            CourtId = m.CourtId,
        }).ToList();
        _db.Matches.AddRange(created);

        await _db.SaveChangesAsync();
        await tx.CommitAsync();
        await ClearSummary(store, eventId);
        await _hub.Clients.All.SendAsync("MatchesChanged");
        return Ok(created.Select(ResultMappings.ToDto));
    }
}
