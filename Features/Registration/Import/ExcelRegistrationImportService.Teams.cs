using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Models;
using static VovinamApi.Services.RegistrationWorkbook;

namespace VovinamApi.Services;

public partial class ExcelRegistrationImportService
{
    // Trả về mã đơn vị tra theo tên, và theo cột "Mã đơn vị" nếu tệp có.
    private async Task<Dictionary<string, Guid>> ImportTeams(IXLWorksheet ws, bool fromAthletes)
    {
        var headers = HeaderMap.Create(ws);
        var nameColumn = headers.Require("Tên đơn vị", "Đơn vị", "Đoàn");
        var codeColumn = headers.Find("Mã đơn vị");
        var logoColumn = fromAthletes ? null : headers.Find(LogoColumns);

        var ids = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        void Index(string key, Guid id)
        {
            if (ids.TryGetValue(key, out var other) && id != other)
                throw new InvalidDataException($"Tên hoặc mã đơn vị bị trùng: {key}. Hãy kiểm tra lại danh sách.");
            ids[key] = id;
        }

        var teams = new Dictionary<string, Team>();
        foreach (var team in await _db.Teams.ToListAsync())
        {
            Index(Identity(team.Ten), team.Id);
            teams[Identity(team.Ten)] = team;
        }

        var inFile = new HashSet<Guid>();
        var firstRow = new Dictionary<string, int>();
        foreach (var row in ws.RowsUsed().Skip(1))
        {
            var name = CellText(row, nameColumn);
            if (name.Length == 0) continue;

            var key = Identity(name);
            // Hai câu lạc bộ khác nhau có thể trùng tên. Gộp lại là lẫn VĐV và huy chương, nên dừng để người nhập phân biệt.
            if (!fromAthletes && !firstRow.TryAdd(key, row.RowNumber()))
                throw new InvalidDataException($"Sheet {ws.Name}: đơn vị \"{name}\" ở dòng {row.RowNumber()} trùng tên với dòng {firstRow[key]}. "
                    + "Nếu là hai đơn vị khác nhau, hãy đổi tên một đơn vị ở cả sheet Đơn vị, VĐV và Trưởng đoàn - HLV. Nếu là một, hãy xóa dòng thừa.");
            var created = !teams.TryGetValue(key, out var team);
            if (team is null)
            {
                teams[key] = team = new Team { Id = Guid.NewGuid(), Ten = name };
                _db.Teams.Add(team);
                _result.DonViMoi++;
            }
            if (inFile.Add(team.Id)) _result.DonVi++;

            if (created || _updateExisting || string.IsNullOrEmpty(team.LogoUrl))
            {
                var (changed, logo) = UseImage("teams", row, logoColumn, $"logo của đơn vị \"{name}\"", team.LogoUrl);
                if (changed) _result.LogoDonVi++;
                if (logo != null) team.LogoUrl = logo;
            }
            else if (HasNewImage("teams", row, logoColumn, team.LogoUrl)) _result.CoTheCapNhat++;

            Index(key, team.Id);
            if (codeColumn is int codeIndex && Identity(CellText(row, codeIndex)) is { Length: > 0 } code)
                Index(code, team.Id);
        }
        if (!fromAthletes)
            _result.DonViNgoaiTep.AddRange(teams.Values.Where(t => !inFile.Contains(t.Id)).Select(t => t.Ten)
                .Order(StringComparer.CurrentCultureIgnoreCase));
        return ids;
    }

    private async Task ImportStaff(IXLWorksheet? ws, Dictionary<string, Guid> teams)
    {
        if (ws is null) return;

        var headers = HeaderMap.Create(ws);
        var teamColumn = headers.Require("Tên đơn vị", "Đơn vị", "Mã đơn vị");
        var nameColumn = headers.Require("Họ tên", "Họ và tên", "Tên");
        var roleColumn = headers.Require("Mã vai trò", "Vai trò");
        var imageColumn = headers.Find(PhotoColumns);

        var known = new Dictionary<string, CanBoDoan>(StringComparer.OrdinalIgnoreCase);
        foreach (var staff in await _db.CanBoDoans.ToListAsync())
            known.TryAdd(StaffKey(staff.TeamId, staff.HoTen, staff.VaiTro), staff);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in ws.RowsUsed().Skip(1))
        {
            var line = $"Sheet {ws.Name}, dòng {row.RowNumber()}";
            var teamName = CellText(row, teamColumn);
            var name = CellText(row, nameColumn);
            var roleName = CellText(row, roleColumn);
            if (teamName + name + roleName == "") continue;

            if (FindTeam(teamName, teams) is not Guid team || name.Length == 0)
            {
                Warn(name.Length == 0 ? $"{line}: thiếu họ tên cán bộ."
                    : $"{line}: không tìm thấy đơn vị \"{teamName}\" của cán bộ {name}.");
                continue;
            }
            if (NormalizeRole(roleName) is not string role)
            {
                Warn($"{line}: vai trò \"{roleName}\" của {name} không hợp lệ, chỉ nhận Trưởng đoàn hoặc HLV.");
                continue;
            }
            var key = StaffKey(team, name, role);
            if (!seen.Add(key))
            {
                Warn($"{line}: cán bộ {name} bị ghi hai lần trong tệp.");
                continue;
            }

            if (known.TryGetValue(key, out var staff) && !_updateExisting && !string.IsNullOrEmpty(staff.AnhDaiDien))
            {
                if (HasNewImage("can-bo-doan", row, imageColumn, staff.AnhDaiDien)) _result.CoTheCapNhat++;
                continue;
            }

            var (changed, image) = UseImage("can-bo-doan", row, imageColumn, $"ảnh cán bộ {name}", staff?.AnhDaiDien);
            if (changed) _result.AnhCanBo++;
            if (staff is null)
            {
                staff = new CanBoDoan { Id = Guid.NewGuid(), TeamId = team, HoTen = name, VaiTro = role };
                _db.CanBoDoans.Add(staff);
                _result.CanBo++;
            }
            else if (changed) _result.CanBoCapNhat++;
            if (image != null) staff.AnhDaiDien = image;
        }
    }
}
