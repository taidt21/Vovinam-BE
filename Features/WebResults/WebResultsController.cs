using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;
using VovinamApi.Services;

namespace VovinamApi.Controllers;

[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/admin/ket-qua-web")]
public class WebResultsController(ApplicationDbContext db, WebResultsPublisher publisher) : ControllerBase
{
    public record EnableDto(string? MaKetNoi);

    private Task<Guid?> TournamentId() =>
        db.Tournaments.OrderBy(t => t.Id).Select(t => (Guid?)t.Id).FirstOrDefaultAsync();

    [HttpGet]
    public async Task<IActionResult> Status()
    {
        var state = publisher.Current;
        var on = state.TournamentId is not null;
        var same = on && state.TournamentId == await TournamentId();
        return Ok(new
        {
            web = state.Host,
            bat = same,
            giaiKhac = on && !same,
            guiLuc = state.SentAt,
            loi = state.Problem,
            loiTu = state.ProblemSince,
            // Đứt mạng chốc lát tự hết, chỉ nhắc BTC khi kéo dài.
            canhBao = same && DateTimeOffset.UtcNow - state.ProblemSince > TimeSpan.FromMinutes(2),
            trang = state.Page,
        });
    }

    [HttpPut]
    public async Task<IActionResult> Enable(EnableDto dto)
    {
        if (await TournamentId() is not Guid id) return Conflict("Chưa có giải nào. Hãy lưu thông tin giải trước.");
        if (!publisher.Enable(id, dto.MaKetNoi))
            return BadRequest("Mã kết nối chưa đúng. Hãy bấm Chép mã ở trang quản trị web rồi dán lại nguyên vẹn.");
        return NoContent();
    }

    [HttpDelete]
    public IActionResult Disable()
    {
        publisher.Disable();
        return NoContent();
    }

    [HttpPost("gui-lai")]
    public IActionResult SendAgain()
    {
        publisher.SendAgain();
        return NoContent();
    }

    [HttpGet("tep")]
    public async Task<IActionResult> Download(CancellationToken token) =>
        await publisher.FileAsync(db, token) is string file
            ? File(Encoding.UTF8.GetBytes(file), "application/json; charset=utf-8")
            : Conflict("Chưa có mã kết nối với web nên chưa tạo được tệp.");
}
