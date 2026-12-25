using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using System.Text.Json.Nodes;
using VovinamApi.DTOs;
using VovinamApi.Infrastructure;
using VovinamApi.Services;

namespace VovinamApi.Controllers;

public partial class MatchesController
{
    [Authorize(Roles = "Admin,BanThuKy")]
    [HttpPut("{id:guid}/finish")]
    public async Task<ActionResult<MatchDto>> Finish(Guid id, FinishMatchDto dto,
        [FromServices] MatchResultService results)
    {
        // Trận chưa mở trên sân nào thì chưa thuộc sân nào. Service đối chiếu CourtId với trận thật.
        if (dto.CourtId != null && !User.CanManageCourt(dto.CourtId)) return this.CourtDenied();
        var result = await results.Finish(id, dto);
        return result.ToResponse(value => Ok(value));
    }

    [Authorize(Roles = "Admin,BanThuKy")]
    [HttpPut("{id:guid}/result-revision")]
    public async Task<IActionResult> ReviseResult(Guid id, ReviseMatchResultDto dto,
        [FromServices] MatchResultService results, [FromServices] LiveCourtStateStore store)
    {
        // CourtId của trận bị xóa khi chốt. Bản lưu để xem lại vẫn giữ sân đã đấu.
        if (User.AssignedCourt() != null)
        {
            var snapshot = await _db.MatchLiveSnapshots.FindAsync(id);
            var court = snapshot == null ? null : (string?)JsonNode.Parse(snapshot.StateJson)?["courtId"];
            if (court != null && !User.CanManageCourt(court))
                return this.CourtDenied("Trận này đã đấu ở sân khác. Chỉ thư ký sân đó hoặc Admin được sửa kết quả.");
        }
        var result = await results.Revise(id, dto);
        if (result.Value is { Changed: true } revision)
        {
            if (revision.SummaryToClear is Guid eventId) await ClearSummary(store, eventId);
            await _hub.Clients.All.SendAsync("MatchesChanged");
        }
        return result.ToResponse(_ => NoContent());
    }
}
