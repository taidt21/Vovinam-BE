using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using VovinamApi.Data;
using VovinamApi.DTOs;
using VovinamApi.Hubs;
using VovinamApi.Infrastructure;
using VovinamApi.Services;

namespace VovinamApi.Controllers;

[ApiController]
[Route("api/quyen-judge-scores")]
public class QuyenJudgeScoresController(QuyenScoreService scores, ApplicationDbContext db,
    LiveCourtStateStore courts) : ControllerBase
{
    [Authorize(Roles = "Admin,BanThuKy")]
    [HttpGet]
    public async Task<ActionResult<List<QuyenJudgeScoreDto>>> GetAll()
        => Ok(await scores.GetAll());

    [HttpGet("locked-results")]
    public async Task<IActionResult> GetLockedResults()
        => Ok(await scores.GetLockedResults());

    [HttpGet("public")]
    public async Task<IActionResult> GetPublic([FromQuery] Guid eventId, [FromQuery] Guid? athleteId, [FromQuery] Guid? teamId)
        => Ok(await scores.GetPublic(eventId, athleteId, teamId));

    [HttpGet("judge")]
    public async Task<IActionResult> GetJudge([FromQuery] Guid eventId, [FromQuery] Guid? athleteId,
        [FromQuery] Guid? teamId, [FromQuery] string giamKhaoId,
        [FromHeader(Name = JudgeDeviceFile.Header)] string? device)
    {
        // Phiếu chưa khóa chỉ hiện cho chính thiết bị đã chấm.
        if (!Guid.TryParse(giamKhaoId, out var judgeId) || !courts.Rules.Current.OwnsDevice(judgeId, device))
            return this.CourtDenied(MatchHub.UnknownDevice);
        return Ok(await scores.GetJudge(eventId, athleteId, teamId, giamKhaoId));
    }

    // Giám định gửi phiếu từ thiết bị riêng. Service kiểm tra lượt và trạng thái khóa.
    [HttpPut]
    public async Task<ActionResult<QuyenJudgeScoreDto>> Upsert(QuyenJudgeScoreUpsertDto dto,
        [FromHeader(Name = JudgeDeviceFile.Header)] string? device)
    {
        var rules = courts.Rules.Current;
        if (!Guid.TryParse(dto.GiamKhaoId, out var judgeId) || !rules.OwnsDevice(judgeId, device))
            return this.CourtDenied(MatchHub.UnknownDevice);
        if (rules.Find(judgeId, dto.CourtId ?? "") is not { Position: >= 1 and <= 5 } judge)
            return this.CourtDenied("Bạn chưa được xếp vị trí giám định trên sân này.");
        dto.GiamKhaoId = judgeId.ToString();
        dto.TenGiamKhao = judge.Name;
        var result = await scores.Upsert(dto);
        return result.ToResponse(value => Ok(value));
    }

    [HttpGet("locks")]
    public async Task<ActionResult<List<QuyenScoreLockDto>>> GetLocks()
        => Ok(await scores.GetLocks());

    [Authorize(Roles = "Admin,BanThuKy")]
    [HttpPut("lock")]
    public async Task<IActionResult> Lock(QuyenScoreLockDto dto)
    {
        if (User.AssignedCourt() is string court && !await db.IsPerformingOnCourtAsync(court, dto.EventId, dto.AthleteId, dto.TeamId))
            return this.CourtDenied(QuyenCourtAccess.Denied);
        var result = await scores.Lock(dto);
        return result.ToResponse(_ => NoContent());
    }

    [Authorize(Roles = "Admin,BanThuKy")]
    [HttpDelete("lock")]
    public async Task<IActionResult> Unlock(
        [FromQuery] Guid eventId, [FromQuery] Guid? athleteId, [FromQuery] Guid? teamId)
    {
        if (User.AssignedCourt() is string court && !await db.IsPerformingOnCourtAsync(court, eventId, athleteId, teamId))
            return this.CourtDenied(QuyenCourtAccess.Denied);
        var result = await scores.Unlock(eventId, athleteId, teamId);
        return result.ToResponse(_ => NoContent());
    }

    [Authorize(Roles = "Admin,BanThuKy")]
    [HttpDelete]
    public async Task<IActionResult> DeleteForPerformance(
        [FromQuery] Guid eventId, [FromQuery] Guid? athleteId, [FromQuery] Guid? teamId)
    {
        if (User.AssignedCourt() is string court && !await db.IsPerformingOnCourtAsync(court, eventId, athleteId, teamId))
            return this.CourtDenied(QuyenCourtAccess.Denied);
        var result = await scores.DeleteForPerformance(eventId, athleteId, teamId);
        return result.ToResponse(_ => NoContent());
    }
}
