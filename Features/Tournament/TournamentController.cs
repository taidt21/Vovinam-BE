using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;
using VovinamApi.DTOs;
using VovinamApi.Hubs;
using VovinamApi.Models;
using VovinamApi.Services;

namespace VovinamApi.Controllers;

// Hiện chỉ có ĐÚNG 1 giải tại 1 thời điểm — API hoạt động kiểu "singleton":
// GET luôn trả về giải duy nhất (tự tạo bản ghi mặc định nếu chưa từng
// có), PUT luôn cập nhật đúng bản ghi đó.
[ApiController]
[Route("api/tournament")]
public class TournamentController : ControllerBase
{
    private readonly ApplicationDbContext _db;
    private readonly IHubContext<MatchHub> _hub;

    public TournamentController(ApplicationDbContext db, IHubContext<MatchHub> hub)
    {
        _db = db;
        _hub = hub;
    }

    [HttpGet]
    public async Task<ActionResult<TournamentDto>> Get()
    {
        var t = await _db.Tournaments.OrderBy(t => t.Id).FirstOrDefaultAsync();
        if (t != null) return Ok(ToDto(t));
        await using var tx = await _db.BeginCompetitionChangeAsync();
        t = await FindOrAddTournament();
        await _db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(ToDto(t));
    }
    [Authorize(Roles = "Admin")]
    [HttpPut]
    public async Task<ActionResult<TournamentDto>> Update(TournamentUpsertDto dto,
        [FromServices] LiveCourtStateStore courts)
    {
        await using var tx = await _db.BeginCompetitionChangeAsync();
        var t = await FindOrAddTournament();
        if (dto.SoSan is int courtCount && courtCount < t.SoSan)
        {
            var busy = await _db.Matches.Where(m => m.CourtId != null && m.TrangThai == "dang_thi")
                .Select(m => m.CourtId!).Union(_db.QuyenLiveSnapshots.Select(q => q.CourtId)).ToListAsync();
            var removed = Enumerable.Range(courtCount + 1, t.SoSan - courtCount)
                .Where(n => busy.Contains($"c{n}")).ToList();
            if (removed.Count > 0)
                return Conflict($"Không thể giảm số sân. Hãy hoàn tất hoặc trả lượt đang mở ở sân {string.Join(", ", removed)} trước.");
        }
        t.Ten = dto.Ten ?? t.Ten;
        t.SoSan = dto.SoSan ?? t.SoSan;
        t.ChoPhepHiepPhu = dto.ChoPhepHiepPhu ?? t.ChoPhepHiepPhu;
        t.HeSoVang = dto.HeSoVang ?? t.HeSoVang;
        t.HeSoBac = dto.HeSoBac ?? t.HeSoBac;
        t.HeSoDong = dto.HeSoDong ?? t.HeSoDong;
        t.ChoPhepDongHangBaQuyen = dto.ChoPhepDongHangBaQuyen ?? t.ChoPhepDongHangBaQuyen;
        t.CuaSoDongThuanGiay = dto.CuaSoDongThuanGiay ?? t.CuaSoDongThuanGiay;
        t.TieuDeThe = dto.TieuDeThe ?? t.TieuDeThe;
        await courts.Rules.SaveTournamentAsync(_db, tx, t);
        // Trang Bàn thư ký chỉ tải Tournament đúng 1 lần lúc mở — nếu tab
        // đó đã mở sẵn từ trước lúc BTC đổi cài đặt (VD tích "cho phép
        // hiệp phụ"), báo ngay để nó tự tải lại, khỏi phải nhớ F5 tay.
        await _hub.Clients.All.SendAsync("TournamentChanged");
        return Ok(ToDto(t));
    }

    private static TournamentDto ToDto(Tournament t) => new()
    {
        Id = t.Id,
        Ten = t.Ten,
        SoSan = t.SoSan,
        ChoPhepHiepPhu = t.ChoPhepHiepPhu,
        HeSoVang = t.HeSoVang,
        HeSoBac = t.HeSoBac,
        HeSoDong = t.HeSoDong,
        ChoPhepDongHangBaQuyen = t.ChoPhepDongHangBaQuyen,
        CuaSoDongThuanGiay = t.CuaSoDongThuanGiay,
        TieuDeThe = t.TieuDeThe,
    };

    // Đọc lại sau khi đã lấy khóa ghi, tránh tạo hai giải ở lần truy cập đầu tiên.
    private async Task<Tournament> FindOrAddTournament()
    {
        var existing = await _db.Tournaments.OrderBy(t => t.Id).FirstOrDefaultAsync();
        if (existing != null) return existing;

        var created = new Tournament { Id = Guid.NewGuid(), Ten = "", SoSan = 1 };
        _db.Tournaments.Add(created);
        return created;
    }
}
