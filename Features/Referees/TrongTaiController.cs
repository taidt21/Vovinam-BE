using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;
using VovinamApi.DTOs;
using VovinamApi.Hubs;
using VovinamApi.Infrastructure;
using VovinamApi.Models;
using VovinamApi.Services;

namespace VovinamApi.Controllers;

[ApiController]
[Route("api/trong-tai")]
public class TrongTaiController : ControllerBase
{
    private readonly ApplicationDbContext _db;
    private readonly IHubContext<MatchHub> _hub;
    private readonly IWebHostEnvironment _env;
    private readonly PressRules _rules;
    private const string OtherCourt = "Trọng tài này thuộc sân khác. Chỉ thư ký sân đó hoặc Admin được thay đổi.";

    private const long AnhKichThuocToiDaByte = 5 * 1024 * 1024;

    public TrongTaiController(ApplicationDbContext db, IHubContext<MatchHub> hub, IWebHostEnvironment env,
        LiveCourtStateStore courts)
    {
        _db = db;
        _hub = hub;
        _env = env;
        _rules = courts.Rules;
    }

    // Mở — thiết bị trọng tài (không đăng nhập admin) cần đọc danh sách
    // này để chọn đúng tên mình lúc vào chấm.
    [HttpGet]
    public ActionResult<List<TrongTaiDto>> GetAll() => Ok(_rules.Current.Roster);

    [Authorize(Roles = "Admin,BanThuKy")]
    [HttpPost]
    public async Task<ActionResult<TrongTaiDto>> Create(TrongTaiCreateDto dto)
    {
        if (string.IsNullOrEmpty(dto.CourtId)) dto.CourtId = User.AssignedCourt();
        if (!User.CanManageCourt(dto.CourtId)) return this.CourtDenied();
        if (dto.ThuTuGiamDinh is not null)
        {
            var loi = await KiemTraTrungSo(dto.CourtId, dto.ThuTuGiamDinh.Value, null);
            if (loi is not null) return loi;
        }

        // Không chỉ định sân (trường hợp thêm từ trang quản lý ở Thiết
        // lập giải) thì tự chia đều vòng tròn qua các sân hiện có — làm
        // ở BACKEND (không phải để frontend tự tính) vì cần đúng SoSan
        // + số trọng tài hiện tại NGAY LÚC LƯU, không lệ thuộc frontend
        // đã tải xong danh sách sân hay chưa (dễ bị race condition, lỡ
        // bấm "Thêm" trước khi tải xong thì lại rơi về null như cũ).
        var courtId = dto.CourtId;
        if (string.IsNullOrEmpty(courtId))
        {
            var tournament = await _db.Tournaments
                .OrderBy(t => t.Id)
                .FirstOrDefaultAsync();
            var soSan = Math.Max(1, tournament?.SoSan ?? 1);
            var soLuongHienCo = await _db.TrongTais.CountAsync();
            courtId = $"c{(soLuongHienCo % soSan) + 1}";
        }

        var trongTai = new TrongTai
        {
            Id = Guid.NewGuid(),
            HoTen = dto.HoTen,
            CourtId = courtId,
            ThuTuGiamDinh = dto.ThuTuGiamDinh,
            DonVi = dto.DonVi,
        };
        _db.TrongTais.Add(trongTai);
        await _rules.SaveAsync(_db, trongTai.Id);
        await _hub.Clients.All.SendAsync("TrongTaiChanged");

        return CreatedAtAction(nameof(GetAll), PressRules.ToDto(trongTai));
    }

    [Authorize(Roles = "Admin,BanThuKy")]
    [HttpPut("{id}")]
    public async Task<IActionResult> Update(Guid id, TrongTaiUpdateDto dto)
    {
        var trongTai = await _db.TrongTais.FirstOrDefaultAsync(t => t.Id == id);
        if (trongTai is null) return NotFound();
        if (!User.CanManageCourt(trongTai.CourtId)) return this.CourtDenied(OtherCourt);
        if (dto.HoTen != null && string.IsNullOrWhiteSpace(dto.HoTen)) return BadRequest("Hãy nhập họ tên trọng tài.");
        var courtId = dto.HasCourt ? dto.CourtId : trongTai.CourtId;
        var position = dto.HasPosition ? dto.ThuTuGiamDinh : trongTai.ThuTuGiamDinh;
        // Được chuyển người của mình sang sân khác, nhưng không được xếp đội hình của sân đó.
        if (position is not null && !User.CanManageCourt(courtId)) return this.CourtDenied(OtherCourt);

        if (position is not null)
        {
            var loi = await KiemTraTrungSo(courtId, position.Value, id);
            if (loi is not null) return loi;
        }

        // CHỈ nhả khoá đúng lúc frontend cũng coi thiết lập cũ hết hạn —
        // frontend giờ CHỈ so courtId để quyết định bắt chọn lại (xem
        // TrongTai.tsx) — kể cả chuyển về dự bị (ThuTuGiamDinh = null,
        // CÙNG sân) máy đó vẫn ở lại (chỉ đổi màn hiển thị, không bị bắt
        // chọn lại nữa), nên KHÔNG được nhả khoá lúc đó — nhả nhầm sẽ mở
        // đường cho người khác chọn TRÙNG tên trong khi họ vẫn đang hoạt
        // động (dù đang là dự bị) trên đúng máy đó.
        var matSan = trongTai.CourtId != courtId;
        if (matSan)
        {
            trongTai.DaChonThietBi = false;
        }

        trongTai.HoTen = dto.HoTen ?? trongTai.HoTen;
        trongTai.CourtId = courtId;
        trongTai.ThuTuGiamDinh = position;
        if (dto.HasUnit) trongTai.DonVi = dto.DonVi;

        await _rules.SaveAsync(_db, trongTai.Id);
        await _hub.Clients.All.SendAsync("TrongTaiChanged");
        return NoContent();
    }

    // Tách riêng khỏi Update ở trên (JSON) vì ảnh cần multipart/form-data
    // — cùng cách làm với TheVdvLogosController, lưu vào đúng
    // wwwroot/uploads/trong-tai/ (không chung thư mục với ảnh VĐV/logo).
    [Authorize(Roles = "Admin,BanThuKy")]
    [HttpPost("{id}/anh")]
    [RequestSizeLimit(AnhKichThuocToiDaByte)]
    public async Task<ActionResult<TrongTaiDto>> UploadAnh(Guid id, IFormFile file)
    {
        var trongTai = await _db.TrongTais.FirstOrDefaultAsync(t => t.Id == id);
        if (trongTai is null) return NotFound();
        if (!User.CanManageCourt(trongTai.CourtId)) return this.CourtDenied(OtherCourt);

        if (file == null || file.Length == 0) return BadRequest("Chưa chọn file.");
        if (file.Length > AnhKichThuocToiDaByte) return BadRequest("File quá 5MB.");
        if (await ImageFiles.ExtensionAsync(file) is not string ext) return BadRequest(ImageFiles.Invalid);

        var webRoot = string.IsNullOrWhiteSpace(_env.WebRootPath)
            ? Path.Combine(_env.ContentRootPath, "wwwroot")
            : _env.WebRootPath;
        var thuMuc = Path.Combine(webRoot, "uploads", "trong-tai");
        Directory.CreateDirectory(thuMuc);

        // Ảnh cũ (nếu có) không xoá ngay — ghi đè bằng tên file MỚI, để
        // lỡ ghi lỗi giữa chừng vẫn còn ảnh cũ dùng tạm, không mất trắng.
        var tenFile = $"{Guid.NewGuid()}{ext}";
        var duongDanDayDu = Path.Combine(thuMuc, tenFile);
        await using (var stream = System.IO.File.Create(duongDanDayDu))
        {
            await file.CopyToAsync(stream);
        }

        var anhCu = trongTai.AnhDaiDien;
        trongTai.AnhDaiDien = $"/uploads/trong-tai/{tenFile}";
        await _rules.SaveAsync(_db, id);

        if (!string.IsNullOrEmpty(anhCu))
        {
            try
            {
                var duongDanCu = Path.Combine(webRoot, anhCu.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
                if (System.IO.File.Exists(duongDanCu)) System.IO.File.Delete(duongDanCu);
            }
            catch
            {
                // Bỏ qua — không để lỗi xoá ảnh cũ chặn mất việc đã lưu ảnh mới.
            }
        }

        await _hub.Clients.All.SendAsync("TrongTaiChanged");
        return Ok(PressRules.ToDto(trongTai));
    }

    [Authorize(Roles = "Admin,BanThuKy")]
    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        var trongTai = await _db.TrongTais.FirstOrDefaultAsync(t => t.Id == id);
        if (trongTai is null) return NotFound();
        if (!User.CanManageCourt(trongTai.CourtId)) return this.CourtDenied(OtherCourt);

        _db.TrongTais.Remove(trongTai);
        await _rules.SaveAsync(_db, trongTai.Id);
        await _hub.Clients.All.SendAsync("TrongTaiChanged");
        return NoContent();
    }

    public sealed record ClaimResponse(string MaThietBi);

    // Mở cho thiết bị trọng tài chưa đăng nhập, chỉ cần chọn tên. Máy đầu tiên
    // chọn nhận mã riêng để gửi phiếu, máy khác không chọn hoặc chấm thay tên đó được nữa.
    // PressRules xử lý lần lượt từng yêu cầu nên hai máy không thể cùng nhận một tên.
    [HttpPost("{id}/chon")]
    public async Task<ActionResult<ClaimResponse>> Chon(Guid id)
    {
        var token = await _rules.ClaimAsync(_db, id);
        if (token is null)
        {
            return _rules.Current.Roster.Any(t => t.Id == id)
                ? Conflict("Tên này đang được dùng trên máy khác. Nhờ Bàn thư ký bấm Reset lựa chọn nếu cần đổi máy.")
                : NotFound();
        }

        await _hub.Clients.All.SendAsync("TrongTaiChanged");
        return Ok(new ClaimResponse(token));
    }

    // Chính thiết bị đang giữ tên bấm "Đổi", hoặc Bàn thư ký đúng sân nhả hộ khi máy hỏng.
    [HttpPost("{id}/bo-chon")]
    public async Task<IActionResult> BoChon(Guid id, [FromHeader(Name = JudgeDeviceFile.Header)] string? device)
    {
        var judge = _rules.Current.Roster.Find(t => t.Id == id);
        if (judge is null) return NotFound();
        var staff = User.IsInRole("Admin") || User.IsInRole("BanThuKy");
        if (!_rules.Current.OwnsDevice(id, device) && !(staff && User.CanManageCourt(judge.CourtId)))
            return this.CourtDenied(staff ? OtherCourt : MatchHub.UnknownDevice);

        await _rules.SaveAsync(_db, id, () => _db.TrongTais
            .Where(t => t.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.DaChonThietBi, false)));

        await _hub.Clients.All.SendAsync("TrongTaiChanged");
        return NoContent();
    }

    // Báo lỗi rõ ràng thay vì để DB ném lỗi unique-index khó hiểu khi 2
    // người bị gán trùng số Giám định trong cùng 1 sân.
    private async Task<ActionResult?> KiemTraTrungSo(string? courtId, int thuTu, Guid? boQuaId)
    {
        var trung = await _db.TrongTais.AnyAsync(t =>
            t.CourtId == courtId && t.ThuTuGiamDinh == thuTu && t.Id != boQuaId);
        return trung ? BadRequest($"Sân này đã có người là Giám định {thuTu} rồi.") : null;
    }
}
