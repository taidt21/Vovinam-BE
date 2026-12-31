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
        if (!await _db.Events.AnyAsync(e => e.Id == eventId && e.Loai == LoaiNoiDung.DoiKhang))
            return BadRequest("Không tìm thấy nội dung đối kháng.");
        if ((await _db.StartedEventsAsync()).Contains(eventId)) return Conflict(EventProgress.StartedMessage);
        // Danh sách rỗng là lệnh reset. Khi bốc thăm mỗi VĐV phải xuất hiện đúng một lần.
        var entrants = matches.SelectMany(m => new[] { m.AthleteRedId, m.AthleteBlueId }).OfType<Guid>();
        if (matches.Count > 0 && await _db.DrawRosterErrorAsync(eventId, false, entrants) is string rosterError)
            return Conflict(rosterError);
        if (matches.Count > 0 && await _db.ManyFightsAsync(eventId) is { Count: > 0 } many)
            return Conflict($"Chưa thể bốc thăm: mỗi VĐV chỉ được thi 1 nội dung đối kháng, nhưng {string.Join(", ", many)} còn đăng ký hạng cân khác. Hãy sửa danh sách đăng ký trước.");
        var old = await _db.Matches.Where(m => m.EventId == eventId).ToListAsync();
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
            TrangThai = "cho_thi", // Sơ đồ mới luôn chưa thi, không nhận kết quả gửi kèm.
        }).ToList();
        _db.Matches.AddRange(created);

        await _db.SaveChangesAsync();
        await tx.CommitAsync();
        await ClearSummary(store, eventId);
        await _hub.Clients.All.SendAsync("MatchesChanged");
        return Ok(created.Select(ResultMappings.ToDto));
    }
}
