using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;
using VovinamApi.Hubs;
using VovinamApi.Infrastructure;
using VovinamApi.Services;

namespace VovinamApi.Controllers;

[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/admin/du-lieu")]
public class TournamentArchiveController(ApplicationDbContext db, IWebHostEnvironment env,
    LiveCourtStateStore courts, ILogger<TournamentArchiveController> logger) : ControllerBase
{
    private string WebRoot => string.IsNullOrWhiteSpace(env.WebRootPath)
        ? Path.Combine(env.ContentRootPath, "wwwroot") : env.WebRootPath;

    [HttpGet("trang-thai")]
    public async Task<IActionResult> Status() => Ok(new { trong = await TournamentArchive.IsEmptyAsync(db) });

    [HttpGet]
    public async Task<IActionResult> Download(CancellationToken token)
    {
        if (courts.Presses.HasPending)
            return Conflict("Còn phiếu đang lưu. Vui lòng thử lại sau vài giây.");
        // Đọc xong cơ sở dữ liệu rồi mới gửi, lỗi đọc vẫn trả được thông báo.
        var at = DateTimeOffset.UtcNow;
        var data = await TournamentArchive.ReadAsync(db, token);
        // Hoàn tất và kiểm tra kích thước trước khi gửi để tránh tải về một bản sao thiếu ảnh.
        try
        {
            var output = TournamentArchiveFile.TemporaryFile();
            Response.RegisterForDisposeAsync(output);
            await TournamentArchive.WriteAsync(data, at, WebRoot, output, token);
            output.Position = 0;
            return File(output, "application/json; charset=utf-8");
        }
        catch (InvalidDataException ex) { return Conflict(ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "Không tạo được tệp sao lưu giải.");
            return Conflict("Chưa tạo được bản sao lưu. Hãy kiểm tra ảnh và dung lượng trống trên máy chủ trước khi xóa giải.");
        }
    }

    [HttpPost]
    [RunsAlone]
    [RequestSizeLimit(TournamentArchiveFile.MaxBytes)]
    public async Task<IActionResult> Upload([FromServices] TournamentResetGate gate,
        [FromServices] IHubContext<MatchHub> hub, CancellationToken token)
    {
        const string busy = "Phần mềm đang có dữ liệu. Hãy tải dữ liệu về, chọn Reset toàn bộ dữ liệu rồi mới nhập.";
        if (!await TournamentArchive.IsEmptyAsync(db)) return Conflict(busy);
        if (Request.ContentLength > TournamentArchiveFile.MaxBytes)
            return BadRequest("Tệp vượt giới hạn nhập 8 GiB.");
        string version;
        try
        {
            await using var images = TournamentArchiveFile.TemporaryFile();
            TournamentArchiveFile file;
            try { file = await TournamentArchiveFile.ParseAsync(Request.Body, images, token); }
            catch (JsonException) { return BadRequest("Tệp không phải JSON hoặc bị thiếu một phần."); }

            // Chỉ tạm chặn các sân sau khi nhận và đọc tệp xong.
            var drained = gate.BeginReset();
            if (drained is null) return Conflict("Đang có một yêu cầu đặt lại hoặc nhập dữ liệu giải.");
            try
            {
                await drained;
                if (!await TournamentArchive.IsEmptyAsync(db)) return Conflict(busy);
                try { await TournamentArchive.ImportAsync(db, file, images, WebRoot); }
                catch (Exception ex) when (ex is DbUpdateException or JsonException or InvalidOperationException or FormatException)
                {
                    logger.LogError(ex, "Tệp dữ liệu giải không hợp lệ.");
                    return BadRequest("Dữ liệu trong tệp không hợp lệ nên chưa nhập gì. Hãy dùng đúng tệp đã tải về từ phần mềm.");
                }
                courts.ClearTournament();
                courts.Rules.Initialize(db);
                foreach (var court in await db.Matches.Where(m => m.TrangThai == "dang_thi" && m.CourtId != null)
                             .Select(m => m.CourtId!).Union(db.QuyenLiveSnapshots.Select(q => q.CourtId)).ToListAsync())
                {
                    try { await CourtSnapshots.RestoreAsync(db, courts, court); }
                    catch (Exception ex) { logger.LogError(ex, "Đã nhập dữ liệu nhưng chưa mở lại được sân {Court}.", court); }
                }
                version = gate.AdvanceVersion();
            }
            finally { gate.EndReset(); }
        }
        catch (InvalidDataException ex) { return BadRequest(ex.Message); }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return StatusCode(ex.StatusCode, "Tệp vượt giới hạn nhập 8 GiB.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "Lỗi đọc hoặc ghi tệp trong lúc nhập giải.");
            return Conflict("Không đọc hoặc ghi được tệp. Hãy kiểm tra kết nối, quyền ghi và dung lượng trống trên máy chủ.");
        }

        try { await hub.Clients.All.SendAsync("TournamentReset", version); }
        catch (Exception ex) { logger.LogWarning(ex, "Đã nhập dữ liệu nhưng chưa gửi được thông báo SignalR."); }
        return NoContent();
    }
}
