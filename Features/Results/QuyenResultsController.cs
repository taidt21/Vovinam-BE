using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using VovinamApi.Data;
using VovinamApi.DTOs;
using VovinamApi.Hubs;
using VovinamApi.Models;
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

    [HttpGet]
    public async Task<ActionResult<List<QuyenResultDto>>> GetAll()
    {
        var results = await _db.QuyenResults.ToListAsync();
        return Ok(results.Select(ToDto));
    }

    [Authorize(Roles = "Admin,BanThuKy")]
    [HttpPut]
    public async Task<ActionResult<QuyenResultDto>> Upsert(QuyenResultUpsertDto dto)
    {
        await using var tx = await _db.BeginCompetitionChangeAsync();
        var existing = await _db.QuyenResults.FirstOrDefaultAsync(r =>
            r.EventId == dto.EventId &&
            r.AthleteId == dto.AthleteId &&
            r.TeamId == dto.TeamId);

        if (existing != null)
        {
            existing.Diem = dto.Diem;
            existing.DiemTru = dto.DiemTru;
            existing.CapNhatLuc = DateTime.UtcNow;
        }
        else
        {
            existing = new QuyenResult
            {
                Id = Guid.NewGuid(),
                EventId = dto.EventId,
                AthleteId = dto.AthleteId,
                TeamId = dto.TeamId,
                Diem = dto.Diem,
                DiemTru = dto.DiemTru,
                CapNhatLuc = DateTime.UtcNow,
            };
            _db.QuyenResults.Add(existing);
        }

        await _db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(ToDto(existing));
    }

    private static QuyenResultDto ToDto(QuyenResult r) => new()
    {
        Id = r.Id,
        EventId = r.EventId,
        AthleteId = r.AthleteId,
        TeamId = r.TeamId,
        Diem = r.Diem,
        DiemTru = r.DiemTru,
        CapNhatLuc = r.CapNhatLuc,
    };

    // Đọc cùng một phiên bản dữ liệu cho bảng tổng sắp, biên bản và màn hình công bố.
    // Giao dịch deferred của SQLite không giành khóa ghi với các sân đang chấm.
    [HttpGet("~/api/results/standings")]
    public async Task<IActionResult> Standings(Guid? eventId, CancellationToken ct)
    {
        await _db.Database.OpenConnectionAsync(ct);
        var connection = _db.Database.GetDbConnection();
        await using var read = connection is Microsoft.Data.Sqlite.SqliteConnection sqlite
            ? sqlite.BeginTransaction(deferred: true)
            : await connection.BeginTransactionAsync(System.Data.IsolationLevel.Snapshot, ct);
        await using var tx = await _db.Database.UseTransactionAsync(read, ct);
        var settings = await _db.Tournaments.AsNoTracking().OrderBy(t => t.Id).FirstOrDefaultAsync(ct)
            ?? new Tournament();
        var events = await _db.Events.AsNoTracking().Where(e => eventId == null || e.Id == eventId)
            .Select(e => new EventInfo(e.Id, e.Loai, e.NhomTuoi)).ToListAsync(ct);
        var matches = await _db.Matches.AsNoTracking().Where(m => eventId == null || m.EventId == eventId)
            .ToListAsync(ct);
        var data = await ReadQuyen(eventId, ct);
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

    private async Task<QuyenData> ReadQuyen(Guid? eventId, CancellationToken ct)
    {
        var orders = await _db.PerformanceOrders.AsNoTracking().Where(o => eventId == null || o.EventId == eventId)
            .ToListAsync(ct);
        var turns = await _db.QuyenLuotHoanThanhs.AsNoTracking().Where(t => eventId == null || t.EventId == eventId)
            .ToListAsync(ct);
        var locked = await _db.QuyenJudgeScores.AsNoTracking().Where(s => (eventId == null || s.EventId == eventId)
            && _db.QuyenScoreLocks.Any(l => l.EventId == s.EventId && l.AthleteId == s.AthleteId && l.TeamId == s.TeamId))
            .ToListAsync(ct);
        return new(orders, turns, ResultMappings.LatestScores(locked).ToList());
    }

    public record TieDecision(string Signature, Guid[] OrderIds);

    [Authorize(Roles = "Admin,BanThuKy")]
    [HttpPost("{eventId:guid}/tie-break")]
    public async Task<IActionResult> DecideTie(Guid eventId, TieDecision decision,
        [FromServices] IHubContext<MatchHub> hub, CancellationToken ct)
    {
        await using var tx = await _db.BeginCompetitionChangeAsync(ct);
        var settings = await _db.Tournaments.AsNoTracking().OrderBy(t => t.Id).FirstOrDefaultAsync(ct) ?? new Tournament();
        var data = await ReadQuyen(eventId, ct);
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
        await hub.Clients.All.SendAsync("QuyenTurnsChanged");
        return NoContent();
    }
}
