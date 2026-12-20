using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using VovinamApi.DTOs;
using VovinamApi.Services;

namespace VovinamApi.Controllers;

[ApiController]
[Route("api/quyen-judge-scores")]
public class QuyenJudgeScoresController(QuyenScoreService scores) : ControllerBase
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
        [FromQuery] Guid? teamId, [FromQuery] string giamKhaoId)
        => Ok(await scores.GetJudge(eventId, athleteId, teamId, giamKhaoId));

    // Giám định gửi phiếu từ thiết bị riêng. Service kiểm tra lượt và trạng thái khóa.
    [HttpPut]
    public async Task<ActionResult<QuyenJudgeScoreDto>> Upsert(QuyenJudgeScoreUpsertDto dto)
    {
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
        var result = await scores.Lock(dto);
        return result.ToResponse(_ => NoContent());
    }

    [Authorize(Roles = "Admin,BanThuKy")]
    [HttpDelete("lock")]
    public async Task<IActionResult> Unlock(
        [FromQuery] Guid eventId, [FromQuery] Guid? athleteId, [FromQuery] Guid? teamId)
    {
        await scores.Unlock(eventId, athleteId, teamId);
        return NoContent();
    }

    [Authorize(Roles = "Admin,BanThuKy")]
    [HttpDelete]
    public async Task<IActionResult> DeleteForPerformance(
        [FromQuery] Guid eventId, [FromQuery] Guid? athleteId, [FromQuery] Guid? teamId)
    {
        await scores.DeleteForPerformance(eventId, athleteId, teamId);
        return NoContent();
    }
}
