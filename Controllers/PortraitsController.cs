using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;
using VovinamApi.Models;

namespace VovinamApi.Controllers;

// Chỉ dùng khi bản ghi trạng thái cũ chưa lưu ảnh đại diện trực tiếp. Nếu
// đoàn có logo thì ưu tiên trả logo để mọi nơi dùng chung avatar tròn theo
// đơn vị. Nếu chưa có logo mới rơi về ảnh mặc định nam/nữ.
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
        var rows = await athletes
            .Select(a => new { a.GioiTinh, TeamLogo = a.Team != null ? a.Team.LogoUrl : null })
            .Take(4)
            .ToListAsync();

        if (rows.Count == 0) return NotFound();

        var teamLogo = rows.Select(r => r.TeamLogo).FirstOrDefault(url => !string.IsNullOrWhiteSpace(url));
        if (!string.IsNullOrWhiteSpace(teamLogo)) return LocalRedirect(teamLogo!);

        var genders = rows.Select(r => r.GioiTinh).Distinct().Take(2).ToList();
        if (genders.Count != 1 || genders[0] == GioiTinh.ChuaXacDinh) return NotFound();
        return LocalRedirect(genders[0] == GioiTinh.Nu ? "/vdv-nu.jpg" : "/vdv-nam.jpg");
    }
}
