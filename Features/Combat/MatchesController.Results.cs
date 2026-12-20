using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using VovinamApi.DTOs;
using VovinamApi.Services;

namespace VovinamApi.Controllers;

public partial class MatchesController
{
    [Authorize(Roles = "Admin,BanThuKy")]
    [HttpPut("{id:guid}/finish")]
    public async Task<ActionResult<MatchDto>> Finish(Guid id, FinishMatchDto dto,
        [FromServices] MatchResultService results)
    {
        var result = await results.Finish(id, dto);
        return result.ToResponse(value => Ok(value));
    }

    [Authorize(Roles = "Admin,BanThuKy")]
    [HttpPut("{id:guid}/result-revision")]
    public async Task<IActionResult> ReviseResult(Guid id, ReviseMatchResultDto dto,
        [FromServices] MatchResultService results, [FromServices] LiveCourtStateStore store)
    {
        var result = await results.Revise(id, dto);
        if (result.Value is { Changed: true } revision)
        {
            if (revision.SummaryToClear is Guid eventId) await ClearSummary(store, eventId);
            await _hub.Clients.All.SendAsync("MatchesChanged");
        }
        return result.ToResponse(_ => NoContent());
    }
}
