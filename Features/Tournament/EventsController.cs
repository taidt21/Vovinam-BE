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
        var ev = FromDto(Guid.NewGuid(), dto);
        if (EventRules.Check(ev) is { Count: > 0 } errors) return BadRequest(string.Join(" ", errors));
        if (await NameTakenAsync(ev)) return Conflict(TakenMessage(ev));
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
        var changed = FromDto(id, dto);
        if (EventRules.Check(changed) is { Count: > 0 } errors) return BadRequest(string.Join(" ", errors));
        // Cùng khóa ghi với bốc thăm, để không sửa được nội dung ngay lúc đang bốc thăm.
        await using var tx = await _db.BeginCompetitionChangeAsync();
        var ev = await _db.Events.FindAsync(id);
        if (ev is null) return NotFound();
        if (await _db.DrawnErrorAsync([id], "Không thể sửa nội dung") is string drawn) return Conflict(drawn);

        if (await NameTakenAsync(changed)) return Conflict(TakenMessage(changed));
        if (ev.Loai != changed.Loai && changed.Loai == LoaiNoiDung.DoiKhang && await _db.ManyFightsAsync(id) is { Count: > 0 } many)
            return Conflict($"Không thể chuyển thành đối kháng vì các VĐV sau đã đăng ký nội dung đối kháng khác: {string.Join(", ", many)}.");

        _db.Entry(ev).CurrentValues.SetValues(changed);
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

        if ((await _db.StartedEventsAsync()).Contains(id)
            || await _db.Matches.AnyAsync(m => m.EventId == id && _db.MatchLiveSnapshots.Any(x => x.Id == m.Id)))
            return Conflict($"Không thể xóa \"{EventNames.Full(ev)}\" vì còn lượt trên sân hoặc đã có dữ liệu thi đấu.");
        // Thứ tự thi không có khóa ngoại tới nội dung, phải tự dọn để không còn dòng mồ côi.
        await _db.PerformanceOrders.Where(o => o.EventId == id).ExecuteDeleteAsync();
        _db.Events.Remove(ev);
        await _db.SaveChangesAsync();
        await tx.CommitAsync();
        await _hub.Clients.All.SendAsync("EventsChanged");
        await _hub.Clients.All.SendAsync("AthletesChanged");
        return NoContent();
    }

    // So trong C# theo đúng quy tắc của nhập Excel: cùng một nội dung ghi khác tên, hoặc hai nội dung trùng tên.
    private async Task<bool> NameTakenAsync(CompetitionEvent ev)
    {
        var sameAge = await _db.Events.AsNoTracking().Where(e => e.Id != ev.Id && e.NhomTuoi == ev.NhomTuoi).ToListAsync();
        return sameAge.Any(other => new Func<CompetitionEvent, string>[] { EventNames.Composed, EventNames.Full }
            .Any(name => RegistrationWorkbook.EventKey(name(other)) == RegistrationWorkbook.EventKey(name(ev))));
    }

    private static string TakenMessage(CompetitionEvent ev) =>
        $"{EventRules.AgeText(ev.NhomTuoi)} đã có nội dung \"{EventNames.Full(ev)}\" rồi.";

    private static string? InvalidField(EventUpsertDto dto)
    {
        if (dto.Loai is not ("quyen" or "doi_khang")) return "Loại nội dung không hợp lệ.";
        if (dto.GioiTinh is not ("nam" or "nu" or "hon_hop")) return "Giới tính của nội dung không hợp lệ.";
        if (dto.KieuHangCan is not ("dung" or "duoi" or "tren")) return "Kiểu hạng cân không hợp lệ.";
        return dto.HinhThucThi is "ca_nhan" or "doi" ? null : "Hình thức thi không hợp lệ.";
    }

    private static CompetitionEvent FromDto(Guid id, EventUpsertDto dto) => new()
    {
        Id = id,
        Ten = dto.Ten ?? "",
        Loai = ParseLoai(dto.Loai),
        GioiTinh = ParseGioiTinh(dto.GioiTinh),
        HinhThucThi = ParseHinhThucThi(dto.HinhThucThi),
        NhomTuoi = dto.NhomTuoi,
        KieuHangCan = ParseKieuHangCan(dto.KieuHangCan),
        HangCan = dto.HangCan,
        CanTu = dto.CanTu,
        ThoiGianBaiGiay = dto.ThoiGianBaiGiay,
        SoNguoiToiThieu = dto.SoNguoiToiThieu,
        SoNguoiToiDa = dto.SoNguoiToiDa,
    };

    private static EventDto ToDto(CompetitionEvent e) => new()
    {
        Id = e.Id,
        Ten = e.Ten,
        TenDayDu = EventNames.Full(e),
        TenNgan = EventNames.Short(e),
        Loai = LoaiToString(e.Loai),
        GioiTinh = GioiTinhToString(e.GioiTinh),
        HinhThucThi = HinhThucThiToString(e.HinhThucThi),
        NhomTuoi = e.NhomTuoi,
        KieuHangCan = KieuHangCanToString(e.KieuHangCan),
        HangCan = e.HangCan,
        CanTu = e.CanTu,
        ThoiGianBaiGiay = e.ThoiGianBaiGiay,
        SoNguoiToiThieu = e.SoNguoiToiThieu,
        SoNguoiToiDa = e.SoNguoiToiDa,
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

    private static KieuHangCan ParseKieuHangCan(string s) => s switch
    {
        "dung" => KieuHangCan.Dung,
        "duoi" => KieuHangCan.Duoi,
        "tren" => KieuHangCan.Tren,
        _ => throw new ArgumentException($"Giá trị 'kieuHangCan' không hợp lệ: {s}"),
    };

    private static string KieuHangCanToString(KieuHangCan k) => k switch
    {
        KieuHangCan.Dung => "dung",
        KieuHangCan.Duoi => "duoi",
        KieuHangCan.Tren => "tren",
        _ => throw new ArgumentException($"KieuHangCan không hợp lệ: {k}"),
    };
}
