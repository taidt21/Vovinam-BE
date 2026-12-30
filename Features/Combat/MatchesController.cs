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
    // dữ liệu — các thao tác SỬA (bốc thăm, chốt và sửa kết quả) bên dưới
    // vẫn giữ nguyên yêu cầu đăng nhập như cũ.
    [HttpGet]
    public async Task<ActionResult<List<MatchDto>>> GetAll()
    {
        var matches = await _db.Matches.ToListAsync();
        return Ok(matches.Select(ResultMappings.ToDto));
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
        DateTimeOffset.TryParse((string?)matchState?["logFromUtc"], out var openedAt);

        // .OrderBy(Luc) PHẢI đứng SAU ToListAsync() — cột DateTimeOffset
        // được lưu dạng chuỗi, ORDER BY trong SQL sẽ so theo chữ chứ
        // không theo thời gian. Đành lấy hết dữ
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
            // Trận bị trả lại rồi mở lại thì nhật ký của lần mở trước không thuộc kết quả này.
            .Where(l => l.luc >= openedAt)
            .OrderBy(l => l.luc)
            .ToList();

        return Ok(new { matchState, log });
    }
}
