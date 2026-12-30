using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;
using VovinamApi.Hubs;
using VovinamApi.Services;

namespace VovinamApi.Controllers;

[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/dashboard")]
public class DashboardPhotosController(ApplicationDbContext db, IWebHostEnvironment env,
    AthleteImageService images, IHubContext<MatchHub> hub, ILogger<DashboardPhotosController> logger) : ControllerBase
{
    private const int MaxBytes = 5 * 1024 * 1024;

    [HttpPost("{folder}/{id:guid}/photo")]
    [RequestSizeLimit(MaxBytes + 64 * 1024)]
    public async Task<IActionResult> Upload(string folder, Guid id, IFormFile file)
    {
        if (folder is not ("teams" or "athletes")) return NotFound();
        if (file == null || file.Length == 0 || file.Length > MaxBytes)
            return BadRequest("Chọn ảnh JPG, PNG hoặc WebP, tối đa 5 MB.");

        if (await ImageFiles.ExtensionAsync(file) is not string extension) return BadRequest(ImageFiles.Invalid);

        var root = string.IsNullOrWhiteSpace(env.WebRootPath) ? Path.Combine(env.ContentRootPath, "wwwroot") : env.WebRootPath;
        var dir = Path.Combine(root, "uploads", folder);
        Directory.CreateDirectory(dir);
        var name = $"{Guid.NewGuid():N}{extension}";
        var path = $"/uploads/{folder}/{name}";
        string? previous = null;
        bool committed = false;
        try
        {
            await using (var output = System.IO.File.Create(Path.Combine(dir, name)))
            {
                await file.CopyToAsync(output, HttpContext.RequestAborted);
            }

            await using var tx = await db.Database.BeginTransactionAsync();
            if (folder == "teams")
            {
                var team = await db.Teams.FindAsync(id);
                if (team == null) return NotFound();
                previous = team.LogoUrl;
                team.LogoUrl = path;
            }
            else
            {
                var athlete = await db.Athletes.FindAsync(id);
                if (athlete == null) return NotFound();
                previous = athlete.AnhDaiDien;
                athlete.AnhDaiDien = path;
            }
            await db.SaveChangesAsync();
            if (previous != null && (folder == "teams"
                ? await db.Teams.AnyAsync(t => t.LogoUrl == previous)
                : await db.Athletes.AnyAsync(a => a.AnhDaiDien == previous)))
                previous = null;
            await tx.CommitAsync();
            committed = true;
        }
        finally
        {
            if (!committed) images.DeleteLocalFile(path, folder);
        }

        images.DeleteLocalFile(previous, folder);
        try { await hub.Clients.All.SendAsync(folder == "teams" ? "TeamsChanged" : "AthletesChanged"); }
        catch (Exception ex) { logger.LogWarning(ex, "Đã lưu ảnh nhưng chưa gửi được thông báo cập nhật."); }
        return Ok(new { path });
    }
}
