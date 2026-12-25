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
    public async Task<ActionResult<DashboardAthleteDto>> Create(DashboardAthleteUpsertDto dto)
    {
        if (!await _db.Teams.AnyAsync(t => t.Id == dto.TeamId))
            return BadRequest("Đoàn không tồn tại");
        if (await _db.DrawnErrorAsync(dto.EventIds, "Không thể đăng ký thêm VĐV") is string drawn) return Conflict(drawn);

        // URL WordPress chỉ là nguồn ban đầu. Backend cố tải ảnh về local;
        // nếu URL lỗi thì vẫn tạo VĐV bình thường với ảnh = null.
        var localImage = await _athleteImages.TryDownloadAsync(
            NormalizeAnhDaiDien(dto.AnhDaiDien),
            HttpContext.RequestAborted);

        var athlete = new Athlete
        {
            Id = Guid.NewGuid(),
            TeamId = dto.TeamId,
            HoTen = dto.HoTen,
            NamSinh = dto.NamSinh,
            GioiTinh = ParseGioiTinh(dto.GioiTinh),
            NhomTuoi = dto.NhomTuoi,
            AnhDaiDien = localImage,
        };
        _db.Athletes.Add(athlete);

        foreach (var eventId in dto.EventIds)
            _db.Registrations.Add(new Registration { Id = Guid.NewGuid(), AthleteId = athlete.Id, EventId = eventId });

        try
        {
            await _db.SaveChangesAsync();
        }
        catch
        {
            // Ảnh đã tải xong nhưng DB không lưu được thì dọn file để không rác.
            _athleteImages.DeleteLocalFile(localImage);
            throw;
        }

        await _hub.Clients.All.SendAsync("AthletesChanged");
        return CreatedAtAction(nameof(GetAll), new DashboardAthleteDto
        {
            Id = athlete.Id,
            HoTen = athlete.HoTen,
            NamSinh = athlete.NamSinh,
            GioiTinh = dto.GioiTinh,
            NhomTuoi = athlete.NhomTuoi,
            AnhDaiDien = athlete.AnhDaiDien,
            TeamId = athlete.TeamId,
            EventIds = dto.EventIds,
        });
    }
    [Authorize(Roles = "Admin")]
    [HttpPut("{id}")]
    public async Task<IActionResult> Update(Guid id, DashboardAthleteUpsertDto dto)
    {
        var athlete = await _db.Athletes.Include(a => a.Registrations).FirstOrDefaultAsync(a => a.Id == id);
        if (athlete is null) return NotFound();

        if (!await _db.Teams.AnyAsync(t => t.Id == dto.TeamId))
            return BadRequest("Đoàn không tồn tại");
        // Cùng quy tắc với nhập Excel: không đổi thành phần sau bốc thăm. Sửa thông tin khác vẫn được.
        var changedEvents = athlete.Registrations.Select(r => r.EventId).ToHashSet();
        changedEvents.SymmetricExceptWith(dto.EventIds);
        if (await _db.DrawnErrorAsync(changedEvents, "Không thể đổi nội dung đăng ký") is string drawn) return Conflict(drawn);

        var oldImage = athlete.AnhDaiDien;
        var requestedImage = NormalizeAnhDaiDien(dto.AnhDaiDien);
        var imageToSave = oldImage;
        var shouldDeleteOldImage = false;

        if (requestedImage is null)
        {
            // Người dùng xóa link ảnh trong form.
            imageToSave = null;
            shouldDeleteOldImage = true;
        }
        else if (_athleteImages.IsManagedLocalPath(requestedImage))
        {
            // Frontend gửi lại đúng đường dẫn local đang có.
            imageToSave = requestedImage;
        }
        else
        {
            // Người dùng nhập URL WordPress mới: tải file mới trước. Nếu tải
            // thất bại thì giữ ảnh cũ để PUT không vô tình làm mất ảnh.
            var downloaded = await _athleteImages.TryDownloadAsync(
                requestedImage,
                HttpContext.RequestAborted);
            if (downloaded is not null)
            {
                imageToSave = downloaded;
                shouldDeleteOldImage = true;
            }
        }

        await using var tx = await _db.Database.BeginTransactionAsync();
        var currentTeam = await _db.Athletes.Where(a => a.Id == id).Select(a => (Guid?)a.TeamId).SingleOrDefaultAsync();
        if (currentTeam != athlete.TeamId || (currentTeam != dto.TeamId && (
            await _db.Matches.AnyAsync(m => (m.AthleteRedId == id || m.AthleteBlueId == id)
                && (m.TrangThai != "cho_thi" || m.NguoiThangId != null))
            || await _db.QuyenResults.AnyAsync(r => r.AthleteId == id)
            || await _db.QuyenJudgeScores.AnyAsync(r => r.AthleteId == id)
            || await _db.QuyenLuotHoanThanhs.AnyAsync(r => r.AthleteId == id))))
        {
            if (shouldDeleteOldImage && imageToSave != oldImage && imageToSave != null)
                _athleteImages.DeleteLocalFile(imageToSave);
            return Conflict("Không thể chuyển đoàn khi hồ sơ vừa thay đổi hoặc VĐV đã có dữ liệu thi đấu.");
        }
        athlete.TeamId = dto.TeamId;
        athlete.HoTen = dto.HoTen;
        athlete.NamSinh = dto.NamSinh;
        athlete.GioiTinh = ParseGioiTinh(dto.GioiTinh);
        athlete.NhomTuoi = dto.NhomTuoi;
        athlete.AnhDaiDien = imageToSave;

        _db.Registrations.RemoveRange(athlete.Registrations);
        foreach (var eventId in dto.EventIds)
            _db.Registrations.Add(new Registration { Id = Guid.NewGuid(), AthleteId = athlete.Id, EventId = eventId });

        try
        {
            await _db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        catch
        {
            // Nếu vừa tải ảnh mới mà DB update lỗi, dọn ảnh mới; ảnh cũ vẫn còn.
            if (!string.Equals(imageToSave, oldImage, StringComparison.OrdinalIgnoreCase))
                _athleteImages.DeleteLocalFile(imageToSave);
            throw;
        }

        if (shouldDeleteOldImage
            && !string.Equals(oldImage, imageToSave, StringComparison.OrdinalIgnoreCase))
        {
            _athleteImages.DeleteLocalFile(oldImage);
        }

        await _hub.Clients.All.SendAsync("AthletesChanged");
        return NoContent();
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

    private static GioiTinh ParseGioiTinh(string s) => s switch
    {
        "nam" => GioiTinh.Nam,
        "nu" => GioiTinh.Nu,
        _ => throw new ArgumentException($"Giá trị 'gioiTinh' không hợp lệ: {s}"),
    };

    private static string GioiTinhToString(GioiTinh g) => g switch
    {
        GioiTinh.Nam => "nam",
        GioiTinh.Nu => "nu",
        _ => throw new ArgumentException($"GioiTinh không hợp lệ: {g}"),
    };
}