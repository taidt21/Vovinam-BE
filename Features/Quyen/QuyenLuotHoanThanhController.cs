using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using VovinamApi.Hubs;
using VovinamApi.Infrastructure;
using VovinamApi.Services;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;
using VovinamApi.DTOs;
using VovinamApi.Models;

namespace VovinamApi.Controllers;

[ApiController]
[Route("api/quyen-luot-hoan-thanh")]
public class QuyenLuotHoanThanhController : ControllerBase
{
    private readonly ApplicationDbContext _db;

    private readonly IHubContext<MatchHub> _hub;

    public QuyenLuotHoanThanhController(ApplicationDbContext db, IHubContext<MatchHub> hub)
    {
        _db = db;
        _hub = hub;
    }

    // Mở — Bàn thư ký cần đọc để biết lượt nào đã xong (kể cả bị loại,
    // chưa đủ điểm) mà không tự động đưa lại vào sân.
    [HttpGet]
    public async Task<ActionResult<List<QuyenLuotHoanThanhDto>>> GetAll()
    {
        var list = await _db.QuyenLuotHoanThanhs.ToListAsync();
        return Ok(
            list.Select(x => new QuyenLuotHoanThanhDto
            {
                EventId = x.EventId,
                AthleteId = x.AthleteId,
                TeamId = x.TeamId,
                LyDo = x.LyDo,
            })
        );
    }

    [Authorize(Roles = "Admin,BanThuKy")]
    [HttpPost]
    public async Task<IActionResult> MarkDone(QuyenLuotHoanThanhUpsertDto dto)
    {
        if (!User.CanManageCourt(dto.CourtId)) return this.CourtDenied();
        await using var tx = await _db.BeginCompetitionChangeAsync();
        var existing = await _db.QuyenLuotHoanThanhs.FirstOrDefaultAsync(x =>
            x.EventId == dto.EventId && x.AthleteId == dto.AthleteId && x.TeamId == dto.TeamId);
        if (dto.CourtId is not null)
        {
            var snapshot = await _db.QuyenLiveSnapshots.FindAsync(dto.CourtId);
            var live = snapshot?.ReadPerformance(dto.EventId, dto.AthleteId, dto.TeamId);
            if (live is null && existing?.LyDo == dto.LyDo) return NoContent();
            if (live is null || (string?)live["trangThai"] != "da_ket_thuc"
                || (long?)live["capNhatLuc"] != dto.CapNhatLuc)
                return Conflict("Lượt thi đã thay đổi. Hãy kiểm tra lại trước khi xác nhận.");
        }
        if (dto.LyDo == "hoan_thanh")
        {
            var locked = await _db.QuyenScoreLocks.AnyAsync(x => x.EventId == dto.EventId
                && x.AthleteId == dto.AthleteId && x.TeamId == dto.TeamId);
            var judges = await _db.QuyenJudgeScores.Where(x => x.EventId == dto.EventId
                && x.AthleteId == dto.AthleteId && x.TeamId == dto.TeamId && x.GiamKhaoId.Trim() != "")
                .Select(x => x.GiamKhaoId).Distinct().CountAsync();
            if (!locked || judges != 5)
                return Conflict("Cần đủ điểm của 5 giám định và khóa điểm trước khi xác nhận hoàn thành.");
        }
        else if (dto.LyDo is not ("chan_thuong" or "quen_bai" or "dung_bai" or "roi_vu_khi" or "loi_may"))
            return BadRequest("Lý do kết thúc lượt không hợp lệ.");
        if (existing != null)
        {
            existing.LyDo = dto.LyDo;
        }
        else
        {
            _db.QuyenLuotHoanThanhs.Add(new QuyenLuotHoanThanh
            {
                Id = Guid.NewGuid(),
                EventId = dto.EventId,
                AthleteId = dto.AthleteId,
                TeamId = dto.TeamId,
                LyDo = dto.LyDo,
            });
        }
        await _db.SaveChangesAsync();
        await tx.CommitAsync();
        await _hub.Clients.All.SendAsync("QuyenTurnsChanged");
        return NoContent();
    }

    [Authorize(Roles = "Admin,BanThuKy")]
    [HttpPost("replay")]
    public async Task<IActionResult> Replay(ReplayQuyenDto dto, [FromServices] LiveCourtStateStore store)
    {
        if (!User.CanManageCourt(dto.CourtId)) return this.CourtDenied();
        IActionResult result = Conflict("Lượt thi đã thay đổi. Hãy tải lại trước khi cho thi lại.");
        await store.WithCourtLockAsync(dto.CourtId, async () =>
        {
            await using var tx = await _db.BeginCompetitionChangeAsync();
            var snapshot = await _db.QuyenLiveSnapshots.FindAsync(dto.CourtId);
            var live = snapshot?.ReadPerformance(dto.EventId, dto.AthleteId, dto.TeamId);
            if (snapshot is null || live is null) return;
            // Lần trước đã commit nhưng máy thư ký chưa nhận được phản hồi.
            if ((long?)live["replayOf"] == dto.CapNhatLuc)
            {
                result = Ok(live);
                return;
            }
            if ((string?)live["trangThai"] != "da_ket_thuc" || (long?)live["capNhatLuc"] != dto.CapNhatLuc)
                return;

            await _db.QuyenJudgeScores.Where(s => s.EventId == dto.EventId
                && s.AthleteId == dto.AthleteId && s.TeamId == dto.TeamId).ExecuteDeleteAsync();
            await _db.QuyenLuotHoanThanhs.Where(s => s.EventId == dto.EventId
                && s.AthleteId == dto.AthleteId && s.TeamId == dto.TeamId).ExecuteDeleteAsync();
            await _db.QuyenScoreLocks.Where(s => s.EventId == dto.EventId
                && s.AthleteId == dto.AthleteId && s.TeamId == dto.TeamId).ExecuteDeleteAsync();
            snapshot.CapNhatLuc = DateTimeOffset.UtcNow;
            live["replayOf"] = dto.CapNhatLuc;
            live["capNhatLuc"] = snapshot.CapNhatLuc.ToUnixTimeMilliseconds();
            live["trangThai"] = "cho_bat_dau";
            live["thoiGianDaTroiGiay"] = 0;
            live["lyDoKetThuc"] = null;
            snapshot.StateJson = live.ToJsonString();
            await _db.SaveChangesAsync();
            await tx.CommitAsync();

            store.SetQuyenState(dto.CourtId, live);
            await _hub.Clients.Group(MatchHub.GroupName(dto.CourtId)).SendAsync("QuyenStateUpdated", dto.CourtId, live);
            await _hub.Clients.All.SendAsync("QuyenScoresChanged", new { dto.EventId, dto.AthleteId, dto.TeamId, kind = "replay" });
            await _hub.Clients.All.SendAsync("QuyenTurnsChanged");
            result = Ok(live);
        });
        return result;
    }

    [Authorize(Roles = "Admin,BanThuKy")]
    [HttpPost("release")]
    public async Task<IActionResult> Release(ReplayQuyenDto dto, [FromServices] LiveCourtStateStore store)
    {
        if (!User.CanManageCourt(dto.CourtId)) return this.CourtDenied();
        IActionResult result = NoContent();
        await store.WithCourtLockAsync(dto.CourtId, async () =>
        {
            await using var tx = await _db.BeginCompetitionChangeAsync();
            var snapshot = await _db.QuyenLiveSnapshots.FindAsync(dto.CourtId);
            if (snapshot is null) return;
            var live = snapshot.ReadPerformance(dto.EventId, dto.AthleteId, dto.TeamId);
            if (live is null) return; // Sân đã chuyển sang lượt khác.
            if ((long?)live["capNhatLuc"] != dto.CapNhatLuc
                || (string?)live["trangThai"] != "da_ket_thuc"
                || !await _db.QuyenLuotHoanThanhs.AnyAsync(s => s.EventId == dto.EventId
                    && s.AthleteId == dto.AthleteId && s.TeamId == dto.TeamId))
            {
                result = Conflict("Trạng thái sân đã thay đổi. Hãy kiểm tra lại.");
                return;
            }
            _db.QuyenLiveSnapshots.Remove(snapshot);
            await _db.SaveChangesAsync();
            await tx.CommitAsync();
            store.ClearQuyenState(dto.CourtId);
            await _hub.Clients.Group(MatchHub.GroupName(dto.CourtId)).SendAsync("QuyenStateCleared", dto.CourtId);
        });
        return result;
    }

    // Cho thi lại = bỏ đánh dấu "đã xong" — không bỏ thì lịch tự động vẫn
    // coi lượt này đã hoàn thành, không đưa lại vào hàng chờ.
    [Authorize(Roles = "Admin,BanThuKy")]
    [HttpDelete]
    public async Task<IActionResult> UnmarkDone(
        [FromQuery] Guid eventId, [FromQuery] Guid? athleteId, [FromQuery] Guid? teamId)
    {
        if (User.AssignedCourt() is string court && !await _db.IsPerformingOnCourtAsync(court, eventId, athleteId, teamId))
            return this.CourtDenied(QuyenCourtAccess.Denied);
        await using var tx = await _db.BeginCompetitionChangeAsync();
        var existing = await _db.QuyenLuotHoanThanhs.Where(x =>
            x.EventId == eventId && x.AthleteId == athleteId && x.TeamId == teamId).ToListAsync();
        _db.QuyenLuotHoanThanhs.RemoveRange(existing);
        await _db.SaveChangesAsync();
        await tx.CommitAsync();
        if (existing.Count > 0) await _hub.Clients.All.SendAsync("QuyenTurnsChanged");
        return NoContent();
    }
}
