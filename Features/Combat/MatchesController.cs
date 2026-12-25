using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using System.Text.Json.Nodes;
using VovinamApi.Data;
using VovinamApi.DTOs;
using VovinamApi.Hubs;
using VovinamApi.Infrastructure;
using VovinamApi.Models;
using VovinamApi.Services;
using VovinamApi.Services.Results;

namespace VovinamApi.Controllers;

[ApiController]
[Route("api/matches")]
public partial class MatchesController : ControllerBase
{
    private readonly ApplicationDbContext _db;
    private readonly IHubContext<MatchHub> _hub;

    public MatchesController(ApplicationDbContext db, IHubContext<MatchHub> hub)
    {
        _db = db;
        _hub = hub;
    }
    // Đọc danh sách trận — CỐ TÌNH để mở, không yêu cầu đăng nhập. Màn
    // hình công khai (/man-hinh-cong-khai, không ai đăng nhập gì cả) cần
    // gọi đúng API này để tính "trận số" hiển thị — trước đây chặn
    // Admin/BanThuKy ở GET này khiến hồ sơ trình duyệt kiosk (mới tinh,
    // chưa từng đăng nhập) nhận lỗi 401, bị code xử lý lỗi chung tự đá
    // thẳng về trang đăng nhập admin. Đây chỉ là ĐỌC (không sửa được gì
    // qua endpoint này), nên mở công khai không phát sinh rủi ro ghi đè
    // dữ liệu — các thao tác SỬA (UpdateOne/ReplaceForEvent) bên dưới
    // vẫn giữ nguyên yêu cầu đăng nhập như cũ.
    [HttpGet]
    public async Task<ActionResult<List<MatchDto>>> GetAll()
    {
        var matches = await _db.Matches.ToListAsync();
        return Ok(matches.Select(ResultMappings.ToDto));
    }

    [Authorize(Roles = "Admin,BanThuKy")]
    [HttpPut("{id}")]
    public async Task<IActionResult> UpdateOne(Guid id, MatchUpdateDto dto,
        [FromServices] LiveCourtStateStore store)
    {
        // API sửa lịch cũng phải đóng phiên ở sân cũ, như luồng đổi trận qua Hub.
        // Lấy khóa sân trước giao dịch để phiếu đang chờ vẫn ghi được vào SQLite.
        var court = await _db.Matches.Where(m => m.Id == id && m.TrangThai == "dang_thi")
            .Select(m => m.CourtId).SingleOrDefaultAsync();
        if ((court != null && !User.CanManageCourt(court)) || (dto.CourtId != null && !User.CanManageCourt(dto.CourtId)))
            return this.CourtDenied();
        if (court == null) return await UpdateCore(id, dto, store, null);

        IActionResult? result = null;
        try
        {
            await store.WithCourtLockAsync(court, async () =>
            {
                result = await UpdateCore(id, dto, store, court);
            });
        }
        catch (HubException ex) { return Conflict(ex.Message); }
        return result!;
    }

    private async Task<IActionResult> UpdateCore(Guid id, MatchUpdateDto dto,
        LiveCourtStateStore store, string? court)
    {
        await using var tx = await _db.BeginCompetitionChangeAsync();
        var match = await _db.Matches.FindAsync(id);
        if (match is null) return NotFound();
        if ((match.TrangThai == "dang_thi" ? match.CourtId : null) != court)
            return Conflict("Trận đã đổi sân. Hãy tải lại lịch.");
        if (match.TrangThai == "da_hoan_thanh" || dto.TrangThai == "da_hoan_thanh"
            || dto.NguoiThangId != match.NguoiThangId)
            return Conflict("Hãy dùng thao tác chốt hoặc sửa kết quả để cập nhật cả nhánh đấu.");
        if (dto.AthleteRedId != match.AthleteRedId || dto.AthleteBlueId != match.AthleteBlueId)
            return Conflict("Trạng thái hoặc VĐV của trận đã thay đổi. Hãy kiểm tra trước khi mở sân.");

        // Một lượt mới (kể cả đấu lại) không được phục hồi snapshot của lượt trước
        // nếu có màn hình JoinCourt giữa lúc cập nhật lịch và lúc thư ký mở sân.
        if (match.TrangThai == "cho_thi" && dto.TrangThai == "dang_thi")
            await _db.MatchLiveSnapshots.Where(snapshot => snapshot.Id == id).ExecuteDeleteAsync();

        if (court != null && dto.TrangThai == "dang_thi" && dto.CourtId != court)
        {
            var snapshot = await _db.MatchLiveSnapshots.FindAsync(id);
            if (snapshot != null && JsonNode.Parse(snapshot.StateJson) is JsonObject state)
            {
                state["courtId"] = dto.CourtId;
                state.Remove("pressSessionId");
                snapshot.StateJson = state.ToJsonString();
            }
        }

        match.AthleteRedId = dto.AthleteRedId;
        match.AthleteBlueId = dto.AthleteBlueId;
        match.TrangThai = dto.TrangThai;
        match.LyDoKetThuc = dto.LyDoKetThuc;
        match.NguoiThangId = dto.NguoiThangId;
        match.CourtId = dto.CourtId;

        await _db.SaveChangesAsync();
        await tx.CommitAsync();
        if (court != null && (dto.TrangThai != "dang_thi" || dto.CourtId != court) &&
            (string?)store.GetMatchState(court)?["matchId"] == id.ToString())
        {
            store.ClearMatchState(court);
            await _hub.Clients.Group(MatchHub.GroupName(court)).SendAsync("MatchStateCleared", court);
        }
        // Báo ngay cho mọi trang BTK đang mở, bất kể đang ở sân nào — thay
        // vì để họ tự phát hiện qua vòng thăm dò 3 giây. Không kèm dữ liệu
        // trong tín hiệu này, ai nhận được tự gọi lại GetAll — đơn giản
        // hơn, không phải lo đồng bộ hình dạng dữ liệu ở 2 nơi.
        await _hub.Clients.All.SendAsync("MatchesChanged");
        return NoContent();
    }

    private async Task ClearSummary(LiveCourtStateStore store, Guid eventId)
    {
        foreach (var (courtId, revision) in store.ClearSummariesForEvent(eventId))
            await _hub.Clients.Group(MatchHub.GroupName(courtId)).SendAsync("EventSummaryCleared", courtId, revision);
    }

    // Dữ liệu đầy đủ cho tính năng "Xem lại trận đã kết thúc" — snapshot
    // (điểm, hiệp, nhắc nhở, cảnh cáo, y tế... tại thời điểm kết thúc)
    // + toàn bộ nhật ký trận đấu, đọc thẳng từ 2 bảng lưu lâu dài
    // (MatchLiveSnapshots, MatchLogEntries) — KHÔNG đụng gì tới
    // LiveCourtStateStore (RAM), vì trận này có thể đã kết thúc từ rất
    // lâu, RAM của sân đó giờ đang phục vụ trận khác hoàn toàn rồi.
    //
    // CỐ TÌNH mở công khai (không yêu cầu đăng nhập) — y hệt lý do ở
    // GetAll phía trên: chỉ đọc, không sửa được gì qua đây.
    [HttpGet("{id}/xem-lai")]
    public async Task<IActionResult> XemLai(Guid id)
    {
        var match = await _db.Matches.FindAsync(id);
        if (match is null) return NotFound();

        var snapshot = await _db.MatchLiveSnapshots.FindAsync(id);
        var matchState = snapshot != null ? JsonNode.Parse(snapshot.StateJson) : null;

        // .OrderBy(Luc) PHẢI đứng SAU ToListAsync() — SQLite không dịch
        // được ORDER BY trên cột kiểu DateTimeOffset thành SQL hợp lệ
        // (lỗi thật đã gặp: "SQLite does not support expressions of
        // type 'DateTimeOffset' in ORDER BY clauses"). Đành lấy hết dữ
        // liệu về trước (số dòng log của 1 trận không nhiều, không đáng
        // lo hiệu năng), rồi sắp xếp lại trên C# (LINQ to Objects) thay
        // vì để EF dịch sang SQL.
        var log = (
            await _db.MatchLogEntries
                .Where(l => l.MatchId == id)
                .Select(l => new
                {
                    id = l.Id.ToString(),
                    luc = l.Luc,
                    noiDung = l.NoiDung,
                    matchTimeLabel = l.MatchTimeLabel,
                    giamDinhId = l.GiamDinhId,
                })
                .ToListAsync()
        )
            .OrderBy(l => l.luc)
            .ToList();

        return Ok(new { matchState, log });
    }
}
