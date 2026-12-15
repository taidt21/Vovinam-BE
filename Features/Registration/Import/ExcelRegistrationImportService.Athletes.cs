using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Models;
using static VovinamApi.Services.RegistrationWorkbook;

namespace VovinamApi.Services;

public partial class ExcelRegistrationImportService
{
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
}