using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using VovinamApi.Hubs;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;
using VovinamApi.DTOs;
using VovinamApi.Models;
using VovinamApi.Services;

namespace VovinamApi.Controllers;

// Dùng cho màn Đoàn & VĐV (BTC/thư ký) — thấy và sửa được MỌI đoàn. Khác
// với /api/athletes (cổng đăng ký) vốn chỉ thấy đúng đoàn của người đang
// đăng nhập — 2 route tách riêng vì 2 mức quyền khác hẳn nhau.
[ApiController]
[Route("api/dashboard/teams")]
public class DashboardTeamsController : ControllerBase
{
    private readonly ApplicationDbContext _db;
    private readonly IHubContext<MatchHub> _hub;

    public DashboardTeamsController(IHubContext<MatchHub> hub, ApplicationDbContext db)
    {
        _db = db;
        _hub = hub;
    }

    [HttpGet]
    public async Task<ActionResult<List<TeamDto>>> GetAll()
    {
        var teams = await _db.Teams
            .Select(t => new TeamDto
            {
                Id = t.Id,
                Ten = t.Ten,
                LogoUrl = t.LogoUrl,
                SoVdv = t.Athletes.Count
            })
            .ToListAsync();
        return Ok(teams);
    }
    [Authorize(Roles = "Admin")]
    [HttpPost]
    public async Task<ActionResult<TeamDto>> Create(TeamUpsertDto dto)
    {
        var ten = dto.Ten.Trim();
        if (await NameTakenAsync(ten, null))
            return Conflict($"Đã có đoàn tên \"{dto.Ten}\" rồi.");

        var team = new Team { Id = Guid.NewGuid(), Ten = ten };
        _db.Teams.Add(team);
        await _db.SaveChangesAsync();
        await _hub.Clients.All.SendAsync("TeamsChanged");
        return Ok(new TeamDto { Id = team.Id, Ten = team.Ten, SoVdv = 0 });
    }
    [Authorize(Roles = "Admin")]
    [HttpPut("{id}")]
    public async Task<IActionResult> Update(Guid id, TeamUpsertDto dto)
    {
        var team = await _db.Teams.FindAsync(id);
        if (team is null) return NotFound();

        var ten = dto.Ten.Trim();
        if (await NameTakenAsync(ten, id))
            return Conflict($"Đã có đoàn tên \"{dto.Ten}\" rồi.");

        team.Ten = ten;
        await _db.SaveChangesAsync();
        await _hub.Clients.All.SendAsync("TeamsChanged");
        return NoContent();
    }

    // So trong C# theo đúng quy tắc của nhập Excel. lower() của SQLite bỏ qua chữ hoa có dấu.
    private async Task<bool> NameTakenAsync(string name, Guid? except)
    {
        var key = RegistrationWorkbook.Identity(name);
        var names = await _db.Teams.Where(t => t.Id != except).Select(t => t.Ten).ToListAsync();
        return names.Any(other => RegistrationWorkbook.Identity(other) == key);
    }

    [Authorize(Roles = "Admin")]
    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        await using var tx = await _db.Database.BeginTransactionAsync();
        var team = await _db.Teams.Include(t => t.Athletes).FirstOrDefaultAsync(t => t.Id == id);
        if (team is null) return NotFound();

        if (team.Athletes.Count > 0)
            return Conflict($"Không thể xóa \"{team.Ten}\" — còn {team.Athletes.Count} VĐV thuộc đoàn này. Xóa hoặc chuyển đoàn cho các VĐV đó trước.");

        var staff = await _db.CanBoDoans.CountAsync(c => c.TeamId == id);
        if (staff > 0)
            return Conflict($"Đoàn còn {staff} cán bộ. Hãy chuyển hoặc xử lý hồ sơ cán bộ trước khi xóa đoàn.");

        var coDiem = await _db.QuyenJudgeScores.AnyAsync(s => s.TeamId == id)
            || await _db.QuyenLuotHoanThanhs.AnyAsync(l => l.TeamId == id)
            || await _db.QuyenResults.AnyAsync(r => r.TeamId == id)
            || await _db.PerformanceOrders.AnyAsync(o => o.TeamId == id);
        if (coDiem)
            return Conflict($"Không thể xóa \"{team.Ten}\" — đã có điểm/kết quả/thứ tự thi quyền đồng đội liên quan tới đoàn này.");

        _db.Teams.Remove(team);
        await _db.SaveChangesAsync();
        await tx.CommitAsync();
        await _hub.Clients.All.SendAsync("TeamsChanged");
        return NoContent();
    }
}
