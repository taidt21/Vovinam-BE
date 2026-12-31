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

[ApiController]
[Route("api/dashboard/athletes")]
public class DashboardAthletesController : ControllerBase
{
    private readonly ApplicationDbContext _db;
    private readonly IHubContext<MatchHub> _hub;
    private readonly AthleteImageService _athleteImages;

    public DashboardAthletesController(IHubContext<MatchHub> hub, ApplicationDbContext db, AthleteImageService athleteImages)
    {
        _db = db;
        _hub = hub;
        _athleteImages = athleteImages;
    }

    [HttpGet]
    public async Task<ActionResult<List<DashboardAthleteDto>>> GetAll()
    {
        var athletes = await _db.Athletes.Include(a => a.Registrations).ToListAsync();
        return Ok(athletes.Select(ToDto));
    }
    [Authorize(Roles = "Admin")]
    [HttpPost]
    public Task<ActionResult<DashboardAthleteDto>> Create(DashboardAthleteUpsertDto dto) => Save(null, dto);

    [Authorize(Roles = "Admin")]
    [HttpPut("{id}")]
    public Task<ActionResult<DashboardAthleteDto>> Update(Guid id, DashboardAthleteUpsertDto dto) => Save(id, dto);

    private async Task<ActionResult<DashboardAthleteDto>> Save(Guid? id, DashboardAthleteUpsertDto dto)
    {
        if (dto.GioiTinh is not ("nam" or "nu")) return BadRequest("Giới tính không hợp lệ.");
        var requested = NormalizeAnhDaiDien(dto.AnhDaiDien);
        var remote = requested != null && !_athleteImages.IsManagedLocalPath(requested);
        Guid? teamBeforeDownload = null;
        if (remote && id.HasValue)
        {
            teamBeforeDownload = await _db.Athletes.Where(a => a.Id == id)
                .Select(a => (Guid?)a.TeamId).SingleOrDefaultAsync();
            if (teamBeforeDownload == null) return NotFound();
        }
        // Tải ảnh bên ngoài khóa ghi. Chỉ dọn tệp vừa tải nếu yêu cầu bị từ chối.
        var downloaded = remote ? await _athleteImages.TryDownloadAsync(requested, HttpContext.RequestAborted) : null;
        var committed = false;
        Athlete athlete;
        string? oldImage;
        try
        {
            await using var tx = await _db.BeginCompetitionChangeAsync();
            if (!await _db.Teams.AnyAsync(t => t.Id == dto.TeamId))
                return BadRequest("Đoàn không tồn tại");
            if (id is Guid athleteId)
            {
                var existing = await _db.Athletes.Include(a => a.Registrations).FirstOrDefaultAsync(a => a.Id == athleteId);
                if (existing is null) return NotFound();
                if (remote && existing.TeamId != teamBeforeDownload)
                    return Conflict("Đoàn của VĐV vừa thay đổi trong lúc tải ảnh. Hãy tải lại hồ sơ.");
                athlete = existing;
            }
            else athlete = new Athlete { Id = Guid.NewGuid(), TeamId = dto.TeamId };

            var wanted = dto.EventIds.ToHashSet();
            var current = athlete.Registrations.Select(r => r.EventId).ToHashSet();
            var changed = current.ToHashSet();
            changed.SymmetricExceptWith(wanted);
            if (athlete.TeamId != dto.TeamId)
            {
                // Đổi đoàn cũng đổi thành viên đội dù danh sách mã nội dung giữ nguyên.
                changed.UnionWith(await _db.Events.Where(e => current.Contains(e.Id) && e.HinhThucThi == HinhThucThi.Doi)
                    .Select(e => e.Id).ToListAsync());
                if (await _db.Matches.AnyAsync(m => (m.AthleteRedId == athlete.Id || m.AthleteBlueId == athlete.Id)
                        && (m.TrangThai != "cho_thi" || m.NguoiThangId != null))
                    || await _db.QuyenResults.AnyAsync(r => r.AthleteId == athlete.Id)
                    || await _db.QuyenJudgeScores.AnyAsync(r => r.AthleteId == athlete.Id)
                    || await _db.QuyenLuotHoanThanhs.AnyAsync(r => r.AthleteId == athlete.Id))
                    return Conflict("Không thể chuyển đoàn khi VĐV đã có dữ liệu thi đấu.");
            }
            var action = id == null ? "Không thể đăng ký thêm VĐV"
                : athlete.TeamId != dto.TeamId ? "Không thể chuyển đoàn" : "Không thể đổi nội dung đăng ký";
            if (changed.Count > 0 && await _db.DrawnErrorAsync(changed, action) is string drawn)
                return Conflict(drawn);
            var events = await _db.Events.Where(e => wanted.Contains(e.Id)).ToListAsync();
            if (events.Count != wanted.Count)
                return Conflict("Nội dung đăng ký đã thay đổi. Hãy tải lại danh sách.");
            // Cùng quy tắc với nhập Excel. Chỉ sửa tên hoặc ảnh thì không xét lại các nội dung đã đăng ký từ trước.
            var gender = dto.GioiTinh == "nam" ? GioiTinh.Nam : GioiTinh.Nu;
            var sameProfile = id != null && athlete.GioiTinh == gender && athlete.NhomTuoi == dto.NhomTuoi;
            var wrong = events.Where(e => !(sameProfile && current.Contains(e.Id)) && !EventRules.IsOpen(e, gender, dto.NhomTuoi))
                .Select(EventNames.Full).Order().ToList();
            if (wrong.Count > 0)
                return BadRequest($"Không đúng giới tính hoặc nhóm tuổi của VĐV: {string.Join(", ", wrong)}.");
            if (events.Any(e => e.Loai == LoaiNoiDung.DoiKhang && !current.Contains(e.Id))
                && EventRules.OneFightError(events) is string fights)
                return BadRequest(fights);

            oldImage = athlete.AnhDaiDien;
            athlete.TeamId = dto.TeamId;
            athlete.HoTen = dto.HoTen;
            athlete.NamSinh = dto.NamSinh;
            athlete.GioiTinh = gender;
            athlete.NhomTuoi = dto.NhomTuoi;
            athlete.AnhDaiDien = remote ? downloaded ?? oldImage : requested;
            if (id == null) _db.Athletes.Add(athlete);

            _db.Registrations.RemoveRange(athlete.Registrations.Where(r => !wanted.Contains(r.EventId)).ToList());
            foreach (var eventId in wanted.Except(current))
                _db.Registrations.Add(new Registration { Id = Guid.NewGuid(), AthleteId = athlete.Id, EventId = eventId });

            await _db.SaveChangesAsync();
            await tx.CommitAsync();
            committed = true;
        }
        finally
        {
            if (!committed && downloaded != null) _athleteImages.DeleteLocalFile(downloaded);
        }

        if (oldImage != null && (requested == null || downloaded != null) && oldImage != athlete.AnhDaiDien)
            _athleteImages.DeleteLocalFile(oldImage);
        await _hub.Clients.All.SendAsync("AthletesChanged");
        if (id != null) return NoContent();
        return CreatedAtAction(nameof(GetAll), ToDto(athlete));
    }
    [Authorize(Roles = "Admin")]
    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        await using var tx = await _db.BeginCompetitionChangeAsync();
        var athlete = await _db.Athletes.FindAsync(id);
        if (athlete is null) return NotFound();

        var coDiem = await _db.QuyenJudgeScores.AnyAsync(s => s.AthleteId == id)
            || await _db.QuyenLuotHoanThanhs.AnyAsync(l => l.AthleteId == id)
            || await _db.QuyenResults.AnyAsync(r => r.AthleteId == id);
        if (coDiem)
            return Conflict($"Không thể xóa \"{athlete.HoTen}\" — đã có điểm/kết quả quyền liên quan tới VĐV này.");

        // Gồm cả VĐV đồng đội, chỉ có tên trong đăng ký chứ không đứng riêng trong thứ tự thi.
        var joined = await _db.Registrations.Where(r => r.AthleteId == id).Select(r => r.EventId)
            .Union(_db.Matches.Where(m => m.AthleteRedId == id || m.AthleteBlueId == id).Select(m => m.EventId))
            .Union(_db.PerformanceOrders.Where(o => o.AthleteId == id).Select(o => o.EventId)).ToListAsync();
        if (await _db.DrawnErrorAsync(joined, $"Không thể xóa \"{athlete.HoTen}\"") is string drawn) return Conflict(drawn);

        var imageToDelete = athlete.AnhDaiDien;
        // Thứ tự thi mồ côi của nội dung đã bị xóa ở phiên bản cũ.
        await _db.PerformanceOrders.Where(o => o.AthleteId == id).ExecuteDeleteAsync();
        _db.Athletes.Remove(athlete);
        await _db.SaveChangesAsync();
        await tx.CommitAsync();
        _athleteImages.DeleteLocalFile(imageToDelete);
        await _hub.Clients.All.SendAsync("AthletesChanged");
        return NoContent();
    }

    private static DashboardAthleteDto ToDto(Athlete a) => new()
    {
        Id = a.Id,
        HoTen = a.HoTen,
        NamSinh = a.NamSinh,
        GioiTinh = GioiTinhToString(a.GioiTinh),
        NhomTuoi = a.NhomTuoi,
        AnhDaiDien = a.AnhDaiDien,
        TeamId = a.TeamId,
        EventIds = a.Registrations.Select(r => r.EventId).ToList(),
    };

    private static string? NormalizeAnhDaiDien(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }

    private static string GioiTinhToString(GioiTinh g) => g switch
    {
        GioiTinh.Nam => "nam",
        GioiTinh.Nu => "nu",
        _ => throw new ArgumentException($"GioiTinh không hợp lệ: {g}"),
    };
}
