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
[Route("api/events")]
public class EventsController : ControllerBase
{
    private readonly ApplicationDbContext _db;

    private readonly IHubContext<MatchHub> _hub;

    public EventsController(ApplicationDbContext db, IHubContext<MatchHub> hub)
    {
        _db = db;
        _hub = hub;
    }

    [HttpGet]
    public async Task<ActionResult<List<EventDto>>> GetAll()
    {
        var events = await _db.Events.ToListAsync();
        var drawn = await _db.DrawnEventsAsync();
        var started = await _db.StartedEventsAsync();
        return Ok(events.Select(e =>
        {
            var dto = ToDto(e);
            dto.DaBocTham = drawn.Contains(e.Id);
            dto.DaThi = started.Contains(e.Id);
            return dto;
        }));
    }
    [Authorize(Roles = "Admin")]
    [HttpPost]
    public async Task<ActionResult<EventDto>> Create(EventUpsertDto dto)
    {
        if (InvalidField(dto) is string error) return BadRequest(error);
        if (await NameTakenAsync(dto, null))
            return Conflict($"Đã có nội dung tên \"{dto.Ten}\" ở Nhóm tuổi {dto.NhomTuoi} rồi.");
        var ev = new CompetitionEvent
        {
            Id = Guid.NewGuid(),
            Ten = dto.Ten.Trim(),
            Loai = ParseLoai(dto.Loai),
            GioiTinh = ParseGioiTinh(dto.GioiTinh),
            HinhThucThi = ParseHinhThucThi(dto.HinhThucThi),
            NhomTuoi = dto.NhomTuoi,
            HangCan = dto.HangCan,
            ThoiGianBaiGiay = dto.ThoiGianBaiGiay,
        };
        _db.Events.Add(ev);
        await _db.SaveChangesAsync();
        await _hub.Clients.All.SendAsync("EventsChanged");
        return CreatedAtAction(nameof(GetAll), ToDto(ev));
    }
    [Authorize(Roles = "Admin")]
    [HttpPut("{id}")]
    public async Task<IActionResult> Update(Guid id, EventUpsertDto dto)
    {
        if (InvalidField(dto) is string error) return BadRequest(error);
        // Cùng khóa ghi với bốc thăm, để không sửa được nội dung ngay lúc đang bốc thăm.
        await using var tx = await _db.BeginCompetitionChangeAsync();
        var ev = await _db.Events.FindAsync(id);
        if (ev is null) return NotFound();
        if (await _db.DrawnErrorAsync([id], "Không thể sửa nội dung") is string drawn) return Conflict(drawn);

        if (await NameTakenAsync(dto, id))
            return Conflict($"Đã có nội dung tên \"{dto.Ten}\" ở Nhóm tuổi {dto.NhomTuoi} rồi.");

        ev.Ten = dto.Ten.Trim();
        ev.Loai = ParseLoai(dto.Loai);
        ev.GioiTinh = ParseGioiTinh(dto.GioiTinh);
        ev.HinhThucThi = ParseHinhThucThi(dto.HinhThucThi);
        ev.NhomTuoi = dto.NhomTuoi;
        ev.HangCan = dto.HangCan;
        ev.ThoiGianBaiGiay = dto.ThoiGianBaiGiay;
        await _db.SaveChangesAsync();
        await tx.CommitAsync();
        await _hub.Clients.All.SendAsync("EventsChanged");
        return NoContent();
    }
    [Authorize(Roles = "Admin")]
    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        await using var tx = await _db.BeginCompetitionChangeAsync();
        var ev = await _db.Events.FindAsync(id);
        if (ev is null) return NotFound();

        var coDiem = await _db.QuyenJudgeScores.AnyAsync(s => s.EventId == id)
            || await _db.QuyenLuotHoanThanhs.AnyAsync(l => l.EventId == id)
            || await _db.QuyenResults.AnyAsync(r => r.EventId == id);
        if (coDiem)
            return Conflict($"Không thể xóa \"{ev.Ten}\" — đã có điểm/kết quả quyền liên quan tới nội dung này.");

        var used = await _db.Matches.CountAsync(m => m.EventId == id && (m.TrangThai != "cho_thi"
            || m.NguoiThangId != null || _db.MatchLiveSnapshots.Any(x => x.Id == m.Id)
            || _db.MatchLogEntries.Any(x => x.MatchId == m.Id)));
        if (used > 0)
            return Conflict($"Nội dung có {used} trận đang thi hoặc đã có lịch sử. Không thể xóa.");
        // Thứ tự thi không có khóa ngoại tới nội dung, phải tự dọn để không còn dòng mồ côi.
        await _db.PerformanceOrders.Where(o => o.EventId == id).ExecuteDeleteAsync();
        _db.Events.Remove(ev);
        await _db.SaveChangesAsync();
        await tx.CommitAsync();
        await _hub.Clients.All.SendAsync("EventsChanged");
        await _hub.Clients.All.SendAsync("AthletesChanged");
        return NoContent();
    }

    // So trong C# theo đúng quy tắc của nhập Excel. lower() của SQLite bỏ qua chữ hoa có dấu.
    private async Task<bool> NameTakenAsync(EventUpsertDto dto, Guid? except)
    {
        var key = RegistrationWorkbook.Identity(dto.Ten);
        var names = await _db.Events.Where(e => e.Id != except && e.NhomTuoi == dto.NhomTuoi)
            .Select(e => e.Ten).ToListAsync();
        return names.Any(other => RegistrationWorkbook.Identity(other) == key);
    }

    private static string? InvalidField(EventUpsertDto dto)
    {
        if (dto.Loai is not ("quyen" or "doi_khang")) return "Loại nội dung không hợp lệ.";
        if (dto.GioiTinh is not ("nam" or "nu" or "hon_hop")) return "Giới tính của nội dung không hợp lệ.";
        return dto.HinhThucThi is "ca_nhan" or "doi" ? null : "Hình thức thi không hợp lệ.";
    }

    private static EventDto ToDto(CompetitionEvent e) => new()
    {
        Id = e.Id,
        Ten = e.Ten,
        Loai = LoaiToString(e.Loai),
        GioiTinh = GioiTinhToString(e.GioiTinh),
        HinhThucThi = HinhThucThiToString(e.HinhThucThi),
        NhomTuoi = e.NhomTuoi,
        HangCan = e.HangCan,
        ThoiGianBaiGiay = e.ThoiGianBaiGiay,
    };

    private static LoaiNoiDung ParseLoai(string s) => s switch
    {
        "quyen" => LoaiNoiDung.Quyen,
        "doi_khang" => LoaiNoiDung.DoiKhang,
        _ => throw new ArgumentException($"Giá trị 'loai' không hợp lệ: {s}"),
    };

    private static string LoaiToString(LoaiNoiDung l) => l switch
    {
        LoaiNoiDung.Quyen => "quyen",
        LoaiNoiDung.DoiKhang => "doi_khang",
        _ => throw new ArgumentException($"LoaiNoiDung không hợp lệ: {l}"),
    };

    private static GioiTinhNoiDung ParseGioiTinh(string s) => s switch
    {
        "nam" => GioiTinhNoiDung.Nam,
        "nu" => GioiTinhNoiDung.Nu,
        "hon_hop" => GioiTinhNoiDung.HonHop,
        _ => throw new ArgumentException($"Giá trị 'gioiTinh' không hợp lệ: {s}"),
    };

    private static string GioiTinhToString(GioiTinhNoiDung g) => g switch
    {
        GioiTinhNoiDung.Nam => "nam",
        GioiTinhNoiDung.Nu => "nu",
        GioiTinhNoiDung.HonHop => "hon_hop",
        _ => throw new ArgumentException($"GioiTinhNoiDung không hợp lệ: {g}"),
    };

    private static HinhThucThi ParseHinhThucThi(string s) => s switch
    {
        "ca_nhan" => HinhThucThi.CaNhan,
        "doi" => HinhThucThi.Doi,
        _ => throw new ArgumentException($"Giá trị 'hinhThucThi' không hợp lệ: {s}"),
    };

    private static string HinhThucThiToString(HinhThucThi h) => h switch
    {
        HinhThucThi.CaNhan => "ca_nhan",
        HinhThucThi.Doi => "doi",
        _ => throw new ArgumentException($"HinhThucThi không hợp lệ: {h}"),
    };
}