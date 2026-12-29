using System.Collections.Concurrent;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;
using static VovinamApi.Services.RegistrationWorkbook;

namespace VovinamApi.Services;

// Nhập tệp Excel do trang đăng ký xuất ra: nội dung thi, đơn vị, cán bộ đoàn rồi đến VĐV.
// Xem trước chạy đúng các bước này nhưng không tải ảnh và không ghi gì.
public partial class ExcelRegistrationImportService
{
    private const int MaxWarnings = 200;
    private const string NotUpdated = "Chưa cập nhật: ";

    private readonly ApplicationDbContext _db;
    private readonly AthleteImageService _imageService;

    private RegistrationImportResult _result = new();
    private bool _updateExisting;
    private HashSet<Guid> _drawn = [];

    // Địa chỉ ảnh cần tải của từng dòng, đường dẫn sau khi tải và ảnh cũ bị thay.
    private readonly Dictionary<(string Folder, int Row), string> _wanted = [];
    private readonly Dictionary<(string Folder, int Row), string> _downloaded = [];
    private readonly List<(string Folder, string Path)> _replaced = [];

    public ExcelRegistrationImportService(
        ApplicationDbContext db,
        AthleteImageService imageService)
    {
        _db = db;
        _imageService = imageService;
    }

    // Nhập riêng nội dung thi. Nhận cả tệp chỉ có nội dung lẫn tệp xuất đầy đủ.
    public async Task<RegistrationImportResult> ImportEventsAsync(Stream stream, bool preview)
    {
        using var wb = OpenWorkbook(stream);
        var sheet = GetSheet(wb, EventSheets) ?? (wb.Worksheets.Count == 1 ? wb.Worksheets.First() : null)
            ?? throw new InvalidDataException("Không tìm thấy sheet \"Nội dung\" trong file Excel.");

        _result = new() { XemTruoc = preview };
        _updateExisting = true;
        await using var tx = preview ? null : await _db.BeginCompetitionChangeAsync();
        _drawn = await _db.DrawnEventsAsync();
        await ImportEvents(sheet);
        if (tx != null)
        {
            await _db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        return _result;
    }

    public async Task<RegistrationImportResult> ImportAsync(Stream stream, bool updateExisting, bool preview)
    {
        using var wb = OpenWorkbook(stream);
        var eventsSheet = GetSheet(wb, EventSheets);
        var teamsSheet = GetSheet(wb, "Đơn vị", "Don vi");
        var staffSheet = GetSheet(wb, "Trưởng đoàn - HLV", "Cán bộ đoàn", "Can bo");
        var athleteSheet = GetSheet(wb, "VĐV", "VDV", "VĐV đăng ký", "Vận động viên");

        if (athleteSheet == null && wb.Worksheets.Count == 1 && eventsSheet == null && teamsSheet == null && staffSheet == null)
            athleteSheet = wb.Worksheets.First();
        // Tệp chỉ có đơn vị hoặc cán bộ đoàn vẫn nhập được.
        if ((athleteSheet ?? staffSheet ?? teamsSheet) is not IXLWorksheet people)
            throw new InvalidDataException(eventsSheet is null
                ? "Không tìm thấy sheet \"VĐV\" trong file Excel."
                : "File này chỉ có nội dung thi. Hãy nhập ở trang Thiết lập giải, mục Nội dung thi.");

        _updateExisting = updateExisting;
        async Task Read(bool dryRun)
        {
            _result = new() { XemTruoc = dryRun };
            _drawn = await _db.DrawnEventsAsync();
            var events = await ImportEvents(eventsSheet);
            var teams = await ImportTeams(teamsSheet ?? people, teamsSheet == null);
            await ImportStaff(staffSheet, teams);
            if (athleteSheet != null) await ImportAthletes(athleteSheet, teams, events);
            if (teamsSheet == null) DropUnusedTeams();
            CheckTeamSizes(events);
        }

        // Luôn chạy thử trước, để chỉ tải những ảnh sẽ dùng và tải xong mới khóa ghi.
        await Read(true);
        if (preview) return _result;
        _db.ChangeTracker.Clear();

        var committed = false;
        try
        {
            await DownloadImages();
            // Cùng khóa ghi với bốc thăm, để không đổi đăng ký ngay lúc đang bốc thăm.
            await using var tx = await _db.BeginCompetitionChangeAsync();
            await Read(false);
            await _db.SaveChangesAsync();
            await tx.CommitAsync();
            committed = true;
            return _result;
        }
        finally
        {
            DeleteUnusedImages(committed);
        }
    }

    // Không tạo đơn vị rỗng chỉ vì tên đó xuất hiện ở một dòng lỗi trong mẫu VĐV.
    private void DropUnusedTeams()
    {
        var used = _db.Athletes.Local.Select(a => a.TeamId)
            .Concat(_db.CanBoDoans.Local.Select(c => c.TeamId)).ToHashSet();
        var unused = _db.Teams.Local.Where(t => _db.Entry(t).State == EntityState.Added && !used.Contains(t.Id)).ToList();
        _db.Teams.RemoveRange(unused);
        _result.DonViMoi -= unused.Count;
        _result.DonVi -= unused.Count;
    }

    private static readonly string[] LogoColumns = ["Link logo", "Logo"];
    private static readonly string[] PhotoColumns =
        ["Link ảnh", "Ảnh", "Ảnh đại diện", "URL ảnh", "Photo URL", "Image URL"];

    // Tải vài ảnh cùng lúc. Tải lần lượt thì giải vài trăm VĐV phải chờ rất lâu.
    private async Task DownloadImages()
    {
        var failures = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        await Parallel.ForEachAsync(_wanted, new ParallelOptions { MaxDegreeOfParallelism = 6 }, async (image, _) =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var path = await _imageService.TryDownloadAsync(image.Value, timeout.Token, image.Key.Folder, failures);
            if (path is null) return;
            lock (_downloaded) _downloaded[image.Key] = path;
        });
    }

    private bool HasNewImage(string folder, IXLRow row, int? column, string? current) =>
        column is int index && CellText(row, index) is { Length: > 0 } source && !_imageService.IsCopyOf(current, source, folder);

    // Dòng này có ảnh khác với ảnh đang lưu hay không, và đường dẫn đã tải. Lúc xem trước chưa tải nên Path trống.
    private (bool Changed, string? Path) UseImage(string folder, IXLRow row, int? column, string label, string? current)
    {
        if (!HasNewImage(folder, row, column, current)) return (false, null);
        var key = (folder, row.RowNumber());
        if (_result.XemTruoc)
        {
            _wanted[key] = CellText(row, column!.Value);
            return (true, null);
        }
        if (!_downloaded.TryGetValue(key, out var path))
        {
            _result.CanhBaoAnh.Add($"Sheet {row.Worksheet.Name}, dòng {row.RowNumber()}: không tải được {label}.");
            return (false, null);
        }
        if (!string.IsNullOrEmpty(current)) _replaced.Add((folder, current));
        return (true, path);
    }

    // Nhập lỗi thì xóa mọi ảnh vừa tải. Nhập xong thì xóa ảnh cũ đã được thay.
    private void DeleteUnusedImages(bool committed)
    {
        var files = _downloaded.Where(x => x.Value != _wanted[x.Key]).Select(x => (x.Key.Folder, Path: x.Value)).ToList();
        if (committed)
        {
            var used = _db.Teams.Local.Select(t => ("teams", t.LogoUrl))
                .Concat(_db.CanBoDoans.Local.Select(c => ("can-bo-doan", c.AnhDaiDien)))
                .Concat(_db.Athletes.Local.Select(a => ("athletes", a.AnhDaiDien))).ToHashSet();
            files = [.. files.Concat(_replaced).Where(file => !used.Contains(file))];
        }
        foreach (var (folder, path) in files) _imageService.DeleteLocalFile(path, folder);
    }

    private void Warn(string message)
    {
        if (_result.CanhBao.Count < MaxWarnings) _result.CanhBao.Add(message);
    }
}
