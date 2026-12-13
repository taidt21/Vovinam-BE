using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using System.Globalization;
using System.Text;
using VovinamApi.Data;
using VovinamApi.Models;

namespace VovinamApi.Services;

public class ExcelRegistrationImportService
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

    private static IXLWorksheet? GetSheet(XLWorkbook wb, params string[] names)
    {
        var normalizedNames = names.Select(x => Normalize(x)).ToHashSet();
        return wb.Worksheets.FirstOrDefault(ws => normalizedNames.Contains(Normalize(ws.Name)));
    }

    private async Task<TeamImportResult> ImportTeams(IXLWorksheet ws, bool fromAthletes)
    {
        var headers = HeaderMap.Create(ws);
        var nameColumn = headers.Require("Tên đơn vị", "Đơn vị", "Đoàn");
        var codeColumn = headers.Find("Mã đơn vị");
        var logoColumn = fromAthletes ? null : headers.Find("Link logo", "Logo");

        var existingTeams = await _db.Teams.ToListAsync();
        var result = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        var created = 0;
        var images = 0;

        void Index(string key, Guid id)
        {
            if (result.TryGetValue(key, out var other) && id != other)
                throw new InvalidDataException($"Tên hoặc mã đơn vị bị trùng: {key}. Hãy kiểm tra lại danh sách.");
            result[key] = id;
        }
        foreach (var team in existingTeams) Index(Identity(team.Ten), team.Id);

        foreach (var row in ws.RowsUsed().Skip(1))
        {
            var name = CellText(row, nameColumn);
            if (string.IsNullOrWhiteSpace(name)) continue;

            var key = Identity(name);
            var team = existingTeams.FirstOrDefault(x => Identity(x.Ten) == key);
            if (team is null)
            {
                team = new Team { Id = Guid.NewGuid(), Ten = name };
                _db.Teams.Add(team);
                existingTeams.Add(team);
                created++;
            }

            if (logoColumn is int logoIndex)
            {
                var logoUrl = CellText(row, logoIndex);
                if (!string.IsNullOrWhiteSpace(logoUrl))
                {
                    var downloaded = UseImage("teams", row.RowNumber());
                    if (!string.IsNullOrWhiteSpace(downloaded))
                    {
                        var oldLogo = team.LogoUrl;
                        team.LogoUrl = downloaded;
                        images++;
                        if (oldLogo != null && oldLogo != downloaded) _previousLogos.Add(oldLogo);
                    }
                    else
                    {
                        _imageWarnings.Add($"Sheet {ws.Name}, dòng {row.RowNumber()}: không tải được logo của đơn vị \"{name}\".");
                    }
                }
            }

            Index(key, team.Id);

            if (codeColumn is int codeIndex)
            {
                var code = Identity(CellText(row, codeIndex));
                if (!string.IsNullOrWhiteSpace(code)) Index(code, team.Id);
            }
        }

        _usedFiles.RemoveWhere(file => file.Folder == "teams");
        foreach (var team in existingTeams)
            if (team.LogoUrl != null) _usedFiles.Add(("teams", team.LogoUrl));
        return new TeamImportResult(result, created, images);
    }

    private async Task<ImportCount> ImportStaff(
        IXLWorksheet? ws,
        TeamImportResult teams)
    {
        if (ws is null) return new ImportCount(0, 0, 0, 0);

        var headers = HeaderMap.Create(ws);
        var teamColumn = headers.Require("Tên đơn vị", "Đơn vị", "Mã đơn vị");
        var nameColumn = headers.Require("Họ tên", "Họ và tên", "Tên");
        var roleColumn = headers.Require("Mã vai trò", "Vai trò");
        var imageColumn = headers.Find("Link ảnh", "Ảnh", "Ảnh đại diện", "URL ảnh");

        var existing = (await _db.CanBoDoans
                .AsNoTracking()
                .Select(x => new { x.TeamId, x.HoTen, x.VaiTro })
                .ToListAsync())
            .Select(x => StaffKey(x.TeamId, x.HoTen, x.VaiTro))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var imported = 0;
        var skipped = 0;
        var images = 0;

        foreach (var row in ws.RowsUsed().Skip(1))
        {
            var rowNumber = row.RowNumber();
            var team = FindTeam(CellText(row, teamColumn), teams.TeamIds);
            var name = CellText(row, nameColumn);
            var role = NormalizeRole(CellText(row, roleColumn));

            if (team is null || string.IsNullOrWhiteSpace(name))
            {
                skipped++;
                Warn($"Sheet {ws.Name}, dòng {rowNumber}: thiếu đơn vị hoặc họ tên cán bộ.");
                continue;
            }

            if (role is null)
            {
                skipped++;
                Warn($"Sheet {ws.Name}, dòng {rowNumber}: vai trò không hợp lệ.");
                continue;
            }

            var key = StaffKey(team.Value, name, role);
            if (!existing.Add(key))
            {
                skipped++;
                Warn($"Sheet {ws.Name}, dòng {rowNumber}: cán bộ \"{name}\" đã tồn tại, bỏ qua.");
                continue;
            }

            var imageUrl = imageColumn is int imageIndex ? CellText(row, imageIndex) : "";
            var downloadedImage = UseImage("can-bo-doan", rowNumber);
            if (!string.IsNullOrWhiteSpace(downloadedImage)) images++;
            else if (!string.IsNullOrWhiteSpace(imageUrl))
                _imageWarnings.Add($"Sheet {ws.Name}, dòng {rowNumber}: không tải được ảnh cán bộ \"{name}\".");

            _db.CanBoDoans.Add(new CanBoDoan
            {
                Id = Guid.NewGuid(),
                TeamId = team.Value,
                HoTen = name,
                VaiTro = role,
                AnhDaiDien = downloadedImage
            });
            imported++;
        }

        return new ImportCount(imported, 0, skipped, images);
    }

    private async Task<ImportCount> ImportAthletes(
        IXLWorksheet ws,
        TeamImportResult teams, bool updateExisting)
    {
        var headers = HeaderMap.Create(ws);
        var teamColumn = headers.Require("Tên đơn vị", "Đơn vị", "Đoàn", "Mã đơn vị");
        var nameColumn = headers.Require("Họ tên", "Họ và tên", "Tên");
        var birthYearColumn = headers.Require("Năm sinh");
        var genderColumn = headers.Require("Giới tính");
        var ageGroupColumn = headers.Require("Mã nhóm tuổi", "Nhóm tuổi");
        var eventsColumn = headers.Find("Nội dung", "Nội dung đăng ký");
        var imageColumn = headers.Find("Link ảnh", "Ảnh", "Ảnh đại diện", "URL ảnh", "Photo URL", "Image URL");

        var existing = (await _db.Athletes.Include(a => a.Registrations).ToListAsync())
            .ToLookup(a => AthleteKey(a.TeamId, a.HoTen, a.NamSinh));
        var drawn = (await _db.Matches.Select(x => x.EventId).Union(
            _db.PerformanceOrders.Select(x => x.EventId)).ToListAsync()).ToHashSet();
        var events = (await _db.Events.AsNoTracking().ToListAsync()).ToLookup(x => EventKey(x.Ten));
        var imported = 0;
        var updated = 0;
        var registrations = 0;
        var skipped = 0;
        var images = 0;
        var rows = ws.RowsUsed().Skip(1).Select(row => new {
            Row = row,
            Team = FindTeam(CellText(row, teamColumn), teams.TeamIds),
            Name = CellText(row, nameColumn),
            Birth = ParseYear(CellText(row, birthYearColumn))
        }).ToList();
        var counts = rows.ToLookup(r => AthleteKey(r.Team ?? Guid.Empty, r.Name, r.Birth));
        foreach (var item in rows)
        {
            var row = item.Row;
            var line = $"Sheet {ws.Name}, dòng {row.RowNumber()}";
            var age = ParseAge(CellText(row, ageGroupColumn));
            var gender = ParseGender(CellText(row, genderColumn));
            if (item.Team is not Guid team || item.Name.Length == 0 || item.Birth == 0 || age == 0 || gender == null)
            {
                skipped++;
                Warn($"{line}: kiểm tra đơn vị, họ tên, năm sinh, giới tính và mã nhóm tuổi (1–4).");
                continue;
            }
            var key = AthleteKey(team, item.Name, item.Birth);
            if (counts[key].Count() != 1 || existing[key].Count() > 1)
            {
                skipped++;
                Warn($"{line}: trùng đơn vị, tên và năm sinh của {item.Name}. Không thể xác định duy nhất VĐV.");
                continue;
            }
            var athlete = existing[key].SingleOrDefault();
            if (athlete != null && (!updateExisting || athlete.GioiTinh != gender || athlete.NhomTuoi != age))
            {
                skipped++;
                Warn($"{line}: {item.Name} đã tồn tại, chưa cho phép cập nhật hoặc khác giới tính/nhóm tuổi.");
                continue;
            }

            var wanted = new HashSet<Guid>();
            var invalid = false;
            var names = eventsColumn is int col ? CellText(row, col) : "";
            foreach (var name in SplitEventNames(names))
            {
                var eligible = events[EventKey(name)].Where(e => e.GioiTinh == GioiTinhNoiDung.HonHop
                    || e.GioiTinh == (gender == GioiTinh.Nam ? GioiTinhNoiDung.Nam : GioiTinhNoiDung.Nu)).ToList();
                var matches = eligible.Where(x => x.NhomTuoi == age).ToList();
                if (matches.Count == 0) matches = eligible.Where(x => x.NhomTuoi == 0).ToList();
                if (matches.Count != 1)
                {
                    Warn($"{line}: không xác định duy nhất nội dung “{name}” theo nhóm tuổi và giới tính. Bỏ qua dòng.");
                    invalid = true;
                    break;
                }
                wanted.Add(matches[0].Id);
            }
            if (invalid) { skipped++; continue; }

            var current = athlete?.Registrations.Select(r => r.EventId).ToHashSet() ?? [];
            // Ô trống không phải lệnh hủy đăng ký. Không đổi thành phần sau bốc thăm.
            if (wanted.Count == 0) wanted.UnionWith(current);
            var changes = new HashSet<Guid>(current);
            changes.SymmetricExceptWith(wanted);
            if (changes.Overlaps(drawn))
            {
                Warn($"{line}: nội dung đã bốc thăm, bỏ qua dòng của {item.Name}.");
                skipped++;
                continue;
            }

            var image = UseImage("athletes", row.RowNumber());
            if (image != null) images++;
            else if (imageColumn is int index && CellText(row, index).Length > 0)
                _imageWarnings.Add($"{line}: không tải được ảnh VĐV {item.Name}.");

            if (athlete == null)
            {
                athlete = new Athlete
                {
                    Id = Guid.NewGuid(),
                    TeamId = team,
                    HoTen = item.Name,
                    NamSinh = item.Birth,
                    GioiTinh = gender.Value,
                    NhomTuoi = age
                };
                _db.Athletes.Add(athlete);
                imported++;
            }
            else if (changes.Count != 0 || (image != null && athlete.AnhDaiDien != image))
            {
                _db.Registrations.RemoveRange(athlete.Registrations.Where(r => !wanted.Contains(r.EventId)).ToList());
                updated++;
            }
            else { skipped++; continue; }

            if (image != null) athlete.AnhDaiDien = image;
            foreach (var eventId in wanted.Except(current))
            {
                _db.Registrations.Add(new Registration { Id = Guid.NewGuid(), AthleteId = athlete.Id, EventId = eventId });
                registrations++;
            }
        }
        return new ImportCount(imported, registrations, skipped, images, updated);
    }

    private void Warn(string message)
    {
        if (_warnings.Count < MaxWarnings) _warnings.Add(message);
    }

    private static Guid? FindTeam(string nameOrCode, Dictionary<string, Guid> teams)
    {
        var key = Identity(nameOrCode);
        return teams.TryGetValue(key, out var id) ? id : null;
    }

    private static string CellText(IXLRow row, int column)
        => Clean(row.Cell(column).GetFormattedString());

    private static int ParseYear(string value) =>
        value.Length == 4 && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var year)
        && year >= 1970 && year <= DateTime.Now.Year ? year : 0;

    private static int ParseAge(string value)
    {
        var text = Identity(value);
        if (text.StartsWith("nhóm tuổi ") || text.StartsWith("nhom tuoi ")) text = text["nhóm tuổi ".Length..];
        return text.Length == 1 && text[0] is >= '1' and <= '4' ? text[0] - '0' : 0;
    }

    private static string Identity(string value) =>
        string.Join(" ", value.Normalize().ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string EventKey(string value) =>
        Normalize(value.Replace('−', '-').Replace('–', '-').Replace('—', '-'), true);

    private static GioiTinh? ParseGender(string value)
    {
        return Identity(value) switch
        {
            "nam" => GioiTinh.Nam,
            "nu" or "nữ" => GioiTinh.Nu,
            _ => null
        };
    }

    private static string? NormalizeRole(string value)
    {
        var text = Normalize(value);
        if (text.Contains("truongdoan")) return "truong_doan";
        if (text == "hlv" || text.Contains("huanluyenvien")) return "huan_luyen_vien";
        return null;
    }

    private static IEnumerable<string> SplitEventNames(string value)
        => value.Split([';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string AthleteKey(Guid teamId, string name, int birthYear)
        => $"{teamId:N}|{Identity(name)}|{birthYear}";

    private static string StaffKey(Guid teamId, string name, string role)
        => $"{teamId:N}|{Identity(name)}|{NormalizeRole(role) ?? Normalize(role)}";

    private static string Clean(string? value) => (value ?? "").Trim();

    private static string Normalize(string? value, bool eventName = false)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";

        var text = value
            .Trim()
            .ToLowerInvariant()
            .Replace("đ", "d")
            .Normalize(NormalizationForm.FormD);

        var chars = text
            .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            .Where(c => char.IsLetterOrDigit(c) || (eventName && c is '+' or '-' or '.' or ','))
            .ToArray();

        return new string(chars).Normalize(NormalizationForm.FormC);
    }

    private sealed record TeamImportResult(Dictionary<string, Guid> TeamIds, int Created, int Images);
    private sealed record ImportCount(int Imported, int Registrations, int Skipped, int Images, int Updated = 0);

    private sealed class HeaderMap
    {
        private readonly string _sheetName;
        private readonly Dictionary<string, int> _columns;

        private HeaderMap(string sheetName, Dictionary<string, int> columns)
        {
            _sheetName = sheetName;
            _columns = columns;
        }

        public static HeaderMap Create(IXLWorksheet ws)
        {
            var headerRow = ws.FirstRowUsed()
                ?? throw new InvalidDataException($"Sheet \"{ws.Name}\" đang trống.");
            var columns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var cell in headerRow.CellsUsed())
            {
                var key = Normalize(cell.GetFormattedString());
                if (!string.IsNullOrWhiteSpace(key)) columns[key] = cell.Address.ColumnNumber;
            }

            return new HeaderMap(ws.Name, columns);
        }

        public int? Find(params string[] aliases)
        {
            foreach (var alias in aliases)
                if (_columns.TryGetValue(Normalize(alias), out var index)) return index;
            return null;
        }

        public int Require(params string[] aliases)
            => Find(aliases)
               ?? throw new InvalidDataException(
                   $"Sheet \"{_sheetName}\" thiếu cột bắt buộc \"{aliases[0]}\".");
    }
}
