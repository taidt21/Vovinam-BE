using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;
using VovinamApi.Models;

namespace VovinamApi.Controllers;

// Chỉ dùng khi bản ghi trạng thái cũ chưa lưu giới tính và ảnh riêng không hiển thị được.
[ApiController]
[Route("api/portraits")]
public class PortraitsController(ApplicationDbContext db) : ControllerBase
{
    [HttpGet("athletes/{id:guid}")]
    public Task<IActionResult> AthletePortrait(Guid id) =>
        Portrait(db.Athletes.Where(a => a.Id == id));

    [HttpGet("matches/{id:guid}/{side}")]
    public Task<IActionResult> MatchPortrait(Guid id, string side)
    {
        if (side is not ("do" or "xanh")) return Task.FromResult<IActionResult>(NotFound());
        var athletes = db.Matches.Where(m => m.Id == id)
            .Select(m => side == "do" ? m.AthleteRedId : m.AthleteBlueId);
        return Portrait(db.Athletes.Where(a => athletes.Contains(a.Id)));
    }

    [HttpGet("teams/{id:guid}/member")]
    public Task<IActionResult> MemberPortrait(Guid id, [FromQuery] string name) =>
        Portrait(db.Athletes.Where(a => a.TeamId == id && a.HoTen == name));

    private async Task<IActionResult> Portrait(IQueryable<Athlete> athletes)
    {
        var genders = await athletes.Select(a => a.GioiTinh).Distinct().Take(2).ToListAsync();
        if (genders.Count != 1) return NotFound();
        return LocalRedirect(genders[0] == GioiTinh.Nu ? "/vdv-nu.jpg" : "/vdv-nam.jpg");
    }
}
