using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using VovinamApi.Hubs;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;
using VovinamApi.DTOs;
using VovinamApi.Models;

namespace VovinamApi.Controllers;

[ApiController]
[Route("api/quyen-judge-scores")]
public class QuyenJudgeScoresController : ControllerBase
{
    private readonly ApplicationDbContext _db;

    private readonly IHubContext<MatchHub> _hub;

    public QuyenJudgeScoresController(ApplicationDbContext db, IHubContext<MatchHub> hub)
    {
        _db = db;
        _hub = hub;
    }

    [Authorize(Roles = "Admin,BanThuKy")]
    [HttpGet]
    public async Task<ActionResult<List<QuyenJudgeScoreDto>>> GetAll()
    {
        var scores = await _db.QuyenJudgeScores.AsNoTracking().ToListAsync();
        return Ok(LatestScores(scores));
    }

    [HttpGet("locked-results")]
    public async Task<IActionResult> GetLockedResults()
    {
        var scores = await _db.QuyenJudgeScores.AsNoTracking()
            .Where(s => _db.QuyenScoreLocks.Any(l => l.EventId == s.EventId
                && l.AthleteId == s.AthleteId && l.TeamId == s.TeamId))
            .ToListAsync();
        return Ok(LatestScores(scores).Select(s => new {
            s.EventId,
            s.AthleteId,
            s.TeamId,
            s.GiamKhaoId,
            s.Diem
        }));
    }

    internal static IEnumerable<QuyenJudgeScoreDto> LatestScores(List<QuyenJudgeScore> scores)
    {
        // Bản cũ có thể có nhiều phiếu của một giám định. Giữ phiếu mới
        // nhất khi đọc để tính điểm; các dòng lịch sử vẫn nằm trong DB.
        var latest = scores.Where(s => !string.IsNullOrWhiteSpace(s.GiamKhaoId))
            .GroupBy(s => new { s.EventId, s.AthleteId, s.TeamId, s.GiamKhaoId })
            .Select(g => g.OrderByDescending(s => s.CapNhatLuc).ThenByDescending(s => s.Id).First());
        return latest.Select(ToDto);
    }

    [HttpGet("public")]
    public async Task<IActionResult> GetPublic([FromQuery] Guid eventId, [FromQuery] Guid? athleteId, [FromQuery] Guid? teamId)
    {
        // Cùng một snapshot SQLite để trạng thái khóa khớp với các phiếu trả về.
        await using var tx = await _db.Database.BeginTransactionAsync();
        var locked = await _db.QuyenScoreLocks.AnyAsync(l =>
            l.EventId == eventId && l.AthleteId == athleteId && l.TeamId == teamId);
        var rows = await _db.QuyenJudgeScores.AsNoTracking()
            .Where(s => s.EventId == eventId && s.AthleteId == athleteId && s.TeamId == teamId)
            .OrderByDescending(s => s.CapNhatLuc).ThenByDescending(s => s.Id)
            .Select(s => new { s.GiamKhaoId, Diem = locked ? (decimal?)s.Diem : null })
            .ToListAsync();
        await tx.CommitAsync();
        return Ok(new { locked, scores = rows.Where(s => !string.IsNullOrWhiteSpace(s.GiamKhaoId)).DistinctBy(s => s.GiamKhaoId) });
    }

    [HttpGet("judge")]
    public async Task<IActionResult> GetJudge([FromQuery] Guid eventId, [FromQuery] Guid? athleteId,
        [FromQuery] Guid? teamId, [FromQuery] string giamKhaoId)
    {
        // Đọc khóa và phiếu của đúng giám định tại cùng một thời điểm.
        await using var tx = await _db.Database.BeginTransactionAsync();
        var locked = await _db.QuyenScoreLocks.AnyAsync(l =>
            l.EventId == eventId && l.AthleteId == athleteId && l.TeamId == teamId);
        var score = await _db.QuyenJudgeScores.AsNoTracking().Where(s => s.EventId == eventId
            && s.AthleteId == athleteId && s.TeamId == teamId && s.GiamKhaoId == giamKhaoId)
            .OrderByDescending(s => s.CapNhatLuc).ThenByDescending(s => s.Id).FirstOrDefaultAsync();
        await tx.CommitAsync();
        return Ok(new { locked, score = score == null ? null : ToDto(score) });
    }

    private Task NotifyChanged(Guid eventId, Guid? athleteId, Guid? teamId, string kind = "score", string? giamKhaoId = null) =>
        _hub.Clients.All.SendAsync("QuyenScoresChanged", new { eventId, athleteId, teamId, kind, giamKhaoId });

    // 1 trọng tài chấm lại (bấm nhầm, sửa điểm) -> ghi đè đúng bản cũ của
    // chính họ, không tạo thêm dòng mới -> không làm sai đếm "đã có mấy
    // người chấm" (luôn tính theo GiamKhaoId duy nhất, không theo số dòng).
    //
    // Trang trọng tài (thiết bị riêng, KHÔNG đăng nhập theo đúng thiết
    // kế — xem TrongTai/QuyenView.tsx) gọi thẳng PUT này để gửi điểm, nên
    // KHÔNG được để [Authorize] ở đây — có JWT đâu mà xác thực. Bảo vệ
    // endpoint này cần cơ chế khác (mã sân) chứ không phải role-based auth.
    //
    // CHÍNH VÌ endpoint này không có auth, "khoá điểm" (yêu cầu mới của
    // Bàn thư ký) không thể chặn bằng role — chặn ngay tại đây, bất kể ai
    // gọi: đã khoá thì từ chối thẳng bằng 409, không quan tâm nguồn gọi.
    [HttpPut]
    public async Task<ActionResult<QuyenJudgeScoreDto>> Upsert(QuyenJudgeScoreUpsertDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.GiamKhaoId))
            return BadRequest("Thiếu mã giám định.");
        await using var tx = await _db.Database.BeginTransactionAsync();
        if (string.IsNullOrWhiteSpace(dto.CourtId)) return BadRequest("Thiếu mã sân của lượt thi.");
        {
            var snapshot = await _db.QuyenLiveSnapshots.FindAsync(dto.CourtId);
            var live = snapshot?.ReadPerformance(dto.EventId, dto.AthleteId, dto.TeamId);
            if (live is null || (long?)live["replayOf"] != dto.ReplayOf || (string?)live["trangThai"] == "cho_bat_dau")
                return Conflict("Lượt thi đã thay đổi. Hãy kiểm tra lại trước khi gửi điểm.");
            var status = (string?)live["trangThai"];
            var elapsed = (double?)live["thoiGianDaTroiGiay"] ?? 0;
            if (status == "dang_thi" && (double?)live["capNhatDongHoLuc"] is double started)
                elapsed += Math.Max(0, (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - started) / 1000);
            if (status != "da_ket_thuc" && (status is not ("dang_thi" or "tam_dung") || elapsed < 30))
                return Conflict("Lượt thi chưa đủ 30 giây để gửi điểm.");
        }
        var daKhoa = await _db.QuyenScoreLocks.AnyAsync(l =>
            l.EventId == dto.EventId && l.AthleteId == dto.AthleteId && l.TeamId == dto.TeamId);
        if (daKhoa)
            return Conflict("Điểm của lượt này đã bị Bàn thư ký khoá, không thể gửi/sửa thêm.");

        var existing = await _db.QuyenJudgeScores.Where(s =>
            s.EventId == dto.EventId &&
            s.AthleteId == dto.AthleteId &&
            s.TeamId == dto.TeamId &&
            s.GiamKhaoId == dto.GiamKhaoId)
            .OrderByDescending(s => s.CapNhatLuc).ThenByDescending(s => s.Id).FirstOrDefaultAsync();

        if (existing != null)
        {
            existing.Diem = dto.Diem;
            existing.TenGiamKhao = dto.TenGiamKhao;
            existing.ChiTietJson = dto.ChiTietJson;
            existing.CapNhatLuc = DateTime.UtcNow;
        }
        else
        {
            existing = new QuyenJudgeScore
            {
                Id = Guid.NewGuid(),
                EventId = dto.EventId,
                AthleteId = dto.AthleteId,
                TeamId = dto.TeamId,
                GiamKhaoId = dto.GiamKhaoId,
                TenGiamKhao = dto.TenGiamKhao,
                Diem = dto.Diem,
                ChiTietJson = dto.ChiTietJson,
                CapNhatLuc = DateTime.UtcNow,
            };
            _db.QuyenJudgeScores.Add(existing);
        }

        await _db.SaveChangesAsync();
        await tx.CommitAsync();
        await NotifyChanged(dto.EventId, dto.AthleteId, dto.TeamId, giamKhaoId: dto.GiamKhaoId);
        return Ok(ToDto(existing));
    }

    // Danh sách MỌI lượt đang bị khoá — CỐ TÌNH mở công khai (không auth),
    // y hệt GetAll() điểm ở trên: cả màn hình BTK lẫn màn hình trọng tài
    // (QuyenView.tsx, cũng không đăng nhập) đều cần đọc được để tự biết
    // khoá/mở khoá mà hiện đúng giao diện — đây chỉ là ĐỌC, không sửa được
    // gì qua endpoint này.
    [HttpGet("locks")]
    public async Task<ActionResult<List<QuyenScoreLockDto>>> GetLocks()
    {
        var locks = await _db.QuyenScoreLocks.ToListAsync();
        return Ok(locks.Select(l => new QuyenScoreLockDto
        {
            EventId = l.EventId,
            AthleteId = l.AthleteId,
            TeamId = l.TeamId,
        }));
    }

    [Authorize(Roles = "Admin,BanThuKy")]
    [HttpPut("lock")]
    public async Task<IActionResult> Lock(QuyenScoreLockDto dto)
    {
        await using var tx = await _db.Database.BeginTransactionAsync();
        var existing = await _db.QuyenScoreLocks.FirstOrDefaultAsync(l =>
            l.EventId == dto.EventId && l.AthleteId == dto.AthleteId && l.TeamId == dto.TeamId);
        if (existing == null)
        {
            var judgeCount = await _db.QuyenJudgeScores.Where(s => s.EventId == dto.EventId
                && s.AthleteId == dto.AthleteId && s.TeamId == dto.TeamId && s.GiamKhaoId.Trim() != "")
                .Select(s => s.GiamKhaoId).Distinct().CountAsync();
            if (judgeCount != 5) return Conflict("Cần đủ điểm của đúng 5 giám định để khoá.");
            _db.QuyenScoreLocks.Add(new QuyenScoreLock
            {
                Id = Guid.NewGuid(),
                EventId = dto.EventId,
                AthleteId = dto.AthleteId,
                TeamId = dto.TeamId,
                KhoaLuc = DateTimeOffset.UtcNow,
            });
            await _db.SaveChangesAsync();
        }
        await tx.CommitAsync();
        if (existing == null) await NotifyChanged(dto.EventId, dto.AthleteId, dto.TeamId, "lock");
        return NoContent();
    }

    // Mở khoá — dành cho lúc BTK lỡ khoá nhầm, hoặc cần cho giám định sửa
    // lại sau khi đã khoá (VD phát hiện lỗi sau khi khoá).
    [Authorize(Roles = "Admin,BanThuKy")]
    [HttpDelete("lock")]
    public async Task<IActionResult> Unlock(
        [FromQuery] Guid eventId, [FromQuery] Guid? athleteId, [FromQuery] Guid? teamId)
    {
        var removed = await _db.QuyenScoreLocks.Where(l => l.EventId == eventId
            && l.AthleteId == athleteId && l.TeamId == teamId).ExecuteDeleteAsync();
        if (removed > 0) await NotifyChanged(eventId, athleteId, teamId, "lock");
        return NoContent();
    }

    // Cho thi lại 1 lượt = xoá sạch điểm CŨ của tất cả giám định cho ĐÚNG
    // lượt đó — không xoá thì giám định chấm lại sẽ trộn lẫn với điểm của
    // lần thi hỏng trước, ra kết quả sai.
    [Authorize(Roles = "Admin,BanThuKy")]
    [HttpDelete]
    public async Task<IActionResult> DeleteForPerformance(
        [FromQuery] Guid eventId, [FromQuery] Guid? athleteId, [FromQuery] Guid? teamId)
    {
        var scores = await _db.QuyenJudgeScores.Where(s =>
            s.EventId == eventId && s.AthleteId == athleteId && s.TeamId == teamId).ToListAsync();
        _db.QuyenJudgeScores.RemoveRange(scores);
        await _db.SaveChangesAsync();
        if (scores.Count > 0) await NotifyChanged(eventId, athleteId, teamId);
        return NoContent();
    }

    private static QuyenJudgeScoreDto ToDto(QuyenJudgeScore s) => new()
    {
        Id = s.Id,
        EventId = s.EventId,
        AthleteId = s.AthleteId,
        TeamId = s.TeamId,
        GiamKhaoId = s.GiamKhaoId,
        TenGiamKhao = s.TenGiamKhao,
        Diem = s.Diem,
        ChiTietJson = s.ChiTietJson,
        CapNhatLuc = s.CapNhatLuc,
    };
}