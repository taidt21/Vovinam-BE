using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Models;
using static VovinamApi.Services.RegistrationWorkbook;

namespace VovinamApi.Services;

public partial class ExcelRegistrationImportService
{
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
}
