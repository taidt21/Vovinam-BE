using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using VovinamApi.Hubs;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;
using VovinamApi.DTOs;
using VovinamApi.Models;

namespace VovinamApi.Controllers;

[ApiController]
[Route("api/performance-orders")]
public class PerformanceOrdersController : ControllerBase
{
    private readonly ApplicationDbContext _db;
    private readonly IHubContext<MatchHub> _hub;

    public PerformanceOrdersController(IHubContext<MatchHub> hub, ApplicationDbContext db)
    {
        _db = db;
        _hub = hub;
    }

    [HttpGet]
    public async Task<ActionResult<List<PerformanceOrderDto>>> GetAll()
    {
        var orders = await _db.PerformanceOrders.ToListAsync();
        return Ok(orders.Select(ToDto));
    }
    [Authorize(Roles = "Admin")]
    [HttpPut("by-event/{eventId}")]
    public async Task<ActionResult<List<PerformanceOrderDto>>> ReplaceForEvent(Guid eventId, List<PerformanceOrderUpsertDto> orders,
        [FromServices] Services.LiveCourtStateStore store, [FromQuery] bool confirmReset = false)
    {
        await using var tx = await _db.Database.BeginTransactionAsync();
        var ev = await _db.Events.FindAsync(eventId);
        if (ev?.Loai != LoaiNoiDung.Quyen) return BadRequest("Không tìm thấy nội dung quyền.");
        var team = ev.HinhThucThi == HinhThucThi.Doi;
        if (orders.Any(o => o.TeamId.HasValue != team || o.AthleteId.HasValue == team)
            || orders.DistinctBy(o => (o.AthleteId, o.TeamId)).Count() != orders.Count
            || orders.DistinctBy(o => o.ThuTu).Count() != orders.Count)
            return BadRequest("Thứ tự hoặc đối tượng thi không hợp lệ.");

        var live = await _db.QuyenLiveSnapshots.AsNoTracking().ToListAsync();
        if (live.Any(x => Guid.TryParse(System.Text.Json.Nodes.JsonNode.Parse(x.StateJson)?["eventId"]?.ToString(),
                out var id) && id == eventId))
            return Conflict("Nội dung đang mở trên sân. Hãy đóng lượt thi trước khi bốc thăm lại.");

        var old = await _db.PerformanceOrders.Where(o => o.EventId == eventId).ToListAsync();
        if (!confirmReset && (old.Count != 0
            || await _db.QuyenJudgeScores.AnyAsync(x => x.EventId == eventId)
            || await _db.QuyenScoreLocks.AnyAsync(x => x.EventId == eventId)
            || await _db.QuyenLuotHoanThanhs.AnyAsync(x => x.EventId == eventId)
            || await _db.QuyenResults.AnyAsync(x => x.EventId == eventId)))
            return Conflict("Đã có dữ liệu thi. Hãy tải lại và xác nhận xóa trước khi bốc thăm lại.");

        await _db.QuyenJudgeScores.Where(x => x.EventId == eventId).ExecuteDeleteAsync();
        await _db.QuyenScoreLocks.Where(x => x.EventId == eventId).ExecuteDeleteAsync();
        await _db.QuyenLuotHoanThanhs.Where(x => x.EventId == eventId).ExecuteDeleteAsync();
        await _db.QuyenResults.Where(x => x.EventId == eventId).ExecuteDeleteAsync();
        _db.PerformanceOrders.RemoveRange(old);

        var created = orders.Select(o => new PerformanceOrder
        {
            Id = Guid.NewGuid(),
            EventId = eventId,
            AthleteId = o.AthleteId,
            TeamId = o.TeamId,
            ThuTu = o.ThuTu,
        }).ToList();
        _db.PerformanceOrders.AddRange(created);

        await _db.SaveChangesAsync();
        await tx.CommitAsync();
        foreach (var (courtId, revision) in store.ClearSummariesForEvent(eventId))
            await _hub.Clients.Group(MatchHub.GroupName(courtId)).SendAsync("EventSummaryCleared", courtId, revision);
        await _hub.Clients.All.SendAsync("PerformanceOrdersChanged");
        if (confirmReset)
        {
            await _hub.Clients.All.SendAsync("QuyenScoresChanged", new { eventId, kind = "reset" });
            await _hub.Clients.All.SendAsync("QuyenTurnsChanged");
        }
        return Ok(created.Select(ToDto));
    }

    private static PerformanceOrderDto ToDto(PerformanceOrder o) => new()
    {
        Id = o.Id,
        EventId = o.EventId,
        AthleteId = o.AthleteId,
        TeamId = o.TeamId,
        ThuTu = o.ThuTu,
    };
}