using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using VovinamApi.Data;
using VovinamApi.DTOs;
using VovinamApi.Hubs;
using VovinamApi.Models;
using VovinamApi.Services;
using VovinamApi.Services.Results;
using static VovinamApi.Services.Results.StandingsCalculator;

namespace VovinamApi.Controllers;

[ApiController]
[Route("api/quyen-results")]
public class QuyenResultsController : ControllerBase
{
    private readonly ApplicationDbContext _db;

    public QuyenResultsController(ApplicationDbContext db)
    {
        _db = db;
    }

    // Đọc cùng một phiên bản dữ liệu cho bảng tổng sắp, biên bản và màn hình công bố.
    // Giao dịch snapshot không giành khóa ghi với các sân đang chấm.
    [HttpGet("~/api/results/standings")]
    public async Task<IActionResult> Standings(Guid? eventId, CancellationToken ct)
    {
        await _db.Database.OpenConnectionAsync(ct);
        var connection = _db.Database.GetDbConnection();
        await using var read = await connection.BeginTransactionAsync(System.Data.IsolationLevel.Snapshot, ct);
        await using var tx = await _db.Database.UseTransactionAsync(read, ct);
        var settings = await _db.Tournaments.AsNoTracking().OrderBy(t => t.Id).FirstOrDefaultAsync(ct)
            ?? new Tournament();
        var events = await _db.Events.AsNoTracking().Where(e => eventId == null || e.Id == eventId)
            .Select(e => new EventInfo(e.Id, e.Loai, e.NhomTuoi)).ToListAsync(ct);
        var matches = await _db.Matches.AsNoTracking().Where(m => eventId == null || m.EventId == eventId)
            .ToListAsync(ct);
        var data = await _db.ReadQuyenAsync(eventId, ct);
        var teams = await _db.Athletes.AsNoTracking().ToDictionaryAsync(a => a.Id, a => a.TeamId, ct);
        await read.CommitAsync(ct);

        var orders = data.Orders.Select(o => new {
            o.Id,
            o.EventId,
            o.AthleteId,
            o.TeamId,
            o.ThuTu,
            roster = o.RosterJson == null ? null : JsonSerializer.Deserialize<JsonElement?>(o.RosterJson)
        });
        var turns = data.Turns.Select(t => new { t.EventId, t.AthleteId, t.TeamId, t.LyDo });
        var scores = data.Scores.Select(s => new { s.EventId, s.AthleteId, s.TeamId, s.GiamKhaoId, s.Diem });
        var (doiKhang, quyen, medalTally) = Calculate(settings, events, matches, data, teams);
        return Ok(new { matches = matches.Select(ResultMappings.ToDto), orders, turns, scores, doiKhang, quyen, medalTally });
    }

    public record TieDecision(string Signature, Guid[] OrderIds);

    [Authorize(Roles = "Admin,BanThuKy")]
    [HttpPost("{eventId:guid}/tie-break")]
    public async Task<IActionResult> DecideTie(Guid eventId, TieDecision decision,
        [FromServices] IHubContext<MatchHub> hub, [FromServices] LiveCourtStateStore store, CancellationToken ct)
    {
        await using var tx = await _db.BeginCompetitionChangeAsync(ct);
        var settings = await _db.Tournaments.AsNoTracking().OrderBy(t => t.Id).FirstOrDefaultAsync(ct) ?? new Tournament();
        var data = await _db.ReadQuyenAsync(eventId, ct);
        var tie = data.Rankings(settings.ChoPhepDongHangBaQuyen).GetValueOrDefault(eventId)?.Ties
            .SingleOrDefault(t => t.Signature == decision.Signature);
        if (tie == null) return Conflict("Kết quả đã thay đổi. Hãy tải lại bảng xếp hạng.");
        if (!tie.OrderIds.Order().SequenceEqual(decision.OrderIds.Order()))
            return BadRequest("Cần xếp đủ từng lượt trong nhóm hòa, không được trùng.");
        var orders = data.Orders.ToDictionary(o => o.Id);
        for (var i = 0; i < decision.OrderIds.Length; i++)
        {
            var order = orders[decision.OrderIds[i]];
            _db.Attach(order);
            order.TieSignature = tie.Signature;
            order.TiePlace = tie.FirstPlace + i;
        }
        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        // Bảng tổng kết đang chiếu có thể còn thứ hạng cũ.
        foreach (var (courtId, revision) in store.ClearSummariesForEvent(eventId))
            await hub.Clients.Group(MatchHub.GroupName(courtId)).SendAsync("EventSummaryCleared", courtId, revision);
        await hub.Clients.All.SendAsync("QuyenTurnsChanged");
        return NoContent();
    }
}
