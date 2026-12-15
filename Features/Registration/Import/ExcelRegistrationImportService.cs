using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;
using static VovinamApi.Services.RegistrationWorkbook;

namespace VovinamApi.Services;

public partial class ExcelRegistrationImportService
{
    private const int MaxWarnings = 200;

    private readonly ApplicationDbContext _db;
    private readonly AthleteImageService _imageService;
    private readonly List<string> _warnings = [];

    private readonly Dictionary<(string Folder, int Row), string> _prepared = [];
    private readonly HashSet<(string Folder, string Path)> _newFiles = [];
    private readonly HashSet<(string Folder, string Path)> _usedFiles = [];
    private readonly HashSet<string> _previousLogos = [];
    private readonly HashSet<string> _unavailableOrigins = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _imageWarnings = [];

    public ExcelRegistrationImportService(
        ApplicationDbContext db,
        AthleteImageService imageService)
    {
        _db = db;
        _imageService = imageService;
    }

    public async Task<object> ImportAsync(Stream stream, bool updateExisting = false)
    {
        _warnings.Clear();

        using var wb = new XLWorkbook(stream);
        var teamsSheet = GetSheet(wb, "Đơn vị", "Don vi");
        var staffSheet = GetSheet(wb, "Trưởng đoàn - HLV", "Cán bộ đoàn", "Can bo");
        var athleteSheet = GetSheet(wb, "VĐV", "VDV", "VĐV đăng ký", "Vận động viên");

        if (athleteSheet == null && wb.Worksheets.Count == 1 && teamsSheet == null && staffSheet == null)
            athleteSheet = wb.Worksheets.First();
        if (athleteSheet is null)
            throw new InvalidDataException("Không tìm thấy sheet \"VĐV\" trong file Excel.");

        var committed = false;
        try
        {
            await PrepareImages(teamsSheet, "teams", "Link logo", "Logo");
            await PrepareImages(staffSheet, "can-bo-doan", "Link ảnh", "Ảnh", "Ảnh đại diện", "URL ảnh");
            await PrepareImages(athleteSheet, "athletes", "Link ảnh", "Ảnh", "Ảnh đại diện", "URL ảnh", "Photo URL", "Image URL");

            await using var tx = await _db.Database.BeginTransactionAsync();

            var teams = await ImportTeams(teamsSheet ?? athleteSheet, teamsSheet == null);
            var staff = await ImportStaff(staffSheet, teams);
            var athletes = await ImportAthletes(athleteSheet, teams, updateExisting);

            if (teamsSheet == null)
            {
                // Không tạo đơn vị rỗng chỉ vì tên đó xuất hiện ở một dòng lỗi trong mẫu VĐV.
                var used = _db.Athletes.Local.Select(a => a.TeamId)
                    .Concat(_db.CanBoDoans.Local.Select(c => c.TeamId)).ToHashSet();
                var unused = _db.Teams.Local.Where(t => _db.Entry(t).State == EntityState.Added && !used.Contains(t.Id))
                    .ToList();
                _db.Teams.RemoveRange(unused);
                teams = teams with { Created = teams.Created - unused.Count };
            }
            await _db.SaveChangesAsync();
            var teamCount = await _db.Teams.CountAsync();
            await tx.CommitAsync();

            committed = true;

            return new
            {
                donVi = teamCount,
                donViMoi = teams.Created,
                logoDonVi = teams.Images,
                canBo = staff.Imported,
                anhCanBo = staff.Images,
                vdv = athletes.Imported,
                vdvCapNhat = athletes.Updated,
                anhVdv = athletes.Images,
                dangKyNoiDung = athletes.Registrations,
                boQua = staff.Skipped + athletes.Skipped,
                canhBaoAnh = _imageWarnings,
                canhBao = _warnings
            };
        }
        finally
        {
            foreach (var file in _newFiles)
                if (!committed || !_usedFiles.Contains(file))
                    _imageService.DeleteLocalFile(file.Path, file.Folder);
            if (committed)
                foreach (var logo in _previousLogos)
                    if (!_usedFiles.Contains(("teams", logo))) _imageService.DeleteLocalFile(logo, "teams");
        }
    }

    private async Task PrepareImages(IXLWorksheet? sheet, string folder, params string[] aliases)
    {
        if (sheet == null || HeaderMap.Create(sheet).Find(aliases) is not int column) return;
        foreach (var row in sheet.RowsUsed().Skip(1))
        {
            var source = CellText(row, column);
            if (source.Length == 0) continue;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var path = await _imageService.TryDownloadAsync(source, timeout.Token, folder, _unavailableOrigins);
            if (path == null) continue;
            _prepared[(folder, row.RowNumber())] = path;
            if (!_imageService.IsManagedLocalPath(source, folder)) _newFiles.Add((folder, path));
        }
    }

    private string? UseImage(string folder, int row)
    {
        if (!_prepared.TryGetValue((folder, row), out var path)) return null;
        _usedFiles.Add((folder, path));
        return path;
    }

    private void Warn(string message)
    {
        if (_warnings.Count < MaxWarnings) _warnings.Add(message);
    }

    private sealed record TeamImportResult(Dictionary<string, Guid> TeamIds, int Created, int Images);
    private sealed record ImportCount(int Imported, int Registrations, int Skipped, int Images, int Updated = 0);
}
