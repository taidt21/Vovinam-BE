using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Models;
using static VovinamApi.Services.RegistrationWorkbook;

namespace VovinamApi.Services;

public partial class ExcelRegistrationImportService
{
    private async Task ImportAthletes(IXLWorksheet ws, Dictionary<string, Guid> teams, List<CompetitionEvent> events)
    {
        var headers = HeaderMap.Create(ws);
        var teamColumn = headers.Require("Tên đơn vị", "Đơn vị", "Đoàn", "Mã đơn vị");
        var nameColumn = headers.Require("Họ tên", "Họ và tên", "Tên");
        var birthYearColumn = headers.Require("Năm sinh");
        var genderColumn = headers.Require("Giới tính");
        var ageGroupColumn = headers.Require("Mã nhóm tuổi", "Nhóm tuổi");
        var eventsColumn = headers.Find("Nội dung", "Nội dung đăng ký");
        var imageColumn = headers.Find(PhotoColumns);

        var existing = (await _db.Athletes.Include(a => a.Registrations).ToListAsync())
            .ToLookup(a => AthleteKey(a.TeamId, a.HoTen, a.NamSinh));
        var catalog = new EventCatalog(events);
        var rows = ws.RowsUsed().Skip(1).Select(row => new
        {
            Row = row,
            TeamName = CellText(row, teamColumn),
            Team = FindTeam(CellText(row, teamColumn), teams),
            Name = CellText(row, nameColumn),
            BirthText = CellText(row, birthYearColumn),
            GenderText = CellText(row, genderColumn),
            AgeText = CellText(row, ageGroupColumn),
            Names = eventsColumn is int col ? SplitEventNames(CellText(row, col)).ToList() : []
        }).Where(r => r.TeamName + r.Name + r.BirthText != "").ToList();
        var counts = rows.Where(r => r.Team != null && r.Name != "")
            .ToLookup(r => AthleteKey(r.Team!.Value, r.Name, ParseYear(r.BirthText)));

        foreach (var item in rows)
        {
            var row = item.Row;
            var hasImage = imageColumn is int index && CellText(row, index).Length > 0;
            void Report(string status, string note) => _result.DongVdv.Add(new AthleteImportRow(row.RowNumber(), item.TeamName,
                item.Name, item.BirthText, item.GenderText, item.AgeText, item.Names, hasImage, status, note));

            var birth = ParseYear(item.BirthText);
            var age = ParseAge(item.AgeText);
            var errors = new List<string>();
            if (item.TeamName == "") errors.Add("Thiếu đơn vị.");
            else if (item.Team == null) errors.Add("Đơn vị không có trong sheet Đơn vị.");
            if (item.Name == "") errors.Add("Thiếu họ tên.");
            if (birth == 0) errors.Add($"Năm sinh phải từ 1970 đến {DateTime.Now.Year}.");
            if (ParseGender(item.GenderText) is not GioiTinh gender)
            {
                gender = default;
                errors.Add("Giới tính chỉ nhận Nam hoặc Nữ.");
            }
            if (age == 0) errors.Add("Nhóm tuổi chỉ nhận 1, 2, 3 hoặc 4.");
            if (errors.Count > 0 || item.Team is not Guid team)
            {
                Report(ImportStatus.Error, string.Join(" ", errors));
                continue;
            }

            var key = AthleteKey(team, item.Name, birth);
            if (counts[key].Count() > 1 || existing[key].Count() > 1)
            {
                Report(ImportStatus.Error, "Có hai người trùng đơn vị, họ tên và năm sinh nên không phân biệt được.");
                continue;
            }
            var athlete = existing[key].SingleOrDefault();
            var wanted = new HashSet<Guid>();
            foreach (var name in item.Names)
                if (catalog.Find(name, gender, age, out var error) is CompetitionEvent e) wanted.Add(e.Id);
                else errors.Add(error);
            if (EventRules.OneFightError(events.Where(e => wanted.Contains(e.Id))) is string fights) errors.Add(fights);
            if (errors.Count > 0)
            {
                Report(ImportStatus.Error, string.Join(" ", errors));
                continue;
            }

            var notes = new List<string>();
            if (athlete != null && athlete.GioiTinh != gender) notes.Add($"Giới tính {GenderText(athlete.GioiTinh)} → {GenderText(gender)}.");
            if (athlete != null && athlete.NhomTuoi != age) notes.Add($"Nhóm tuổi {athlete.NhomTuoi} → {age}.");
            var newProfile = notes.Count > 0;

            var current = athlete?.Registrations.Select(r => r.EventId).ToHashSet() ?? [];
            // Ô trống không phải lệnh hủy đăng ký. Chỉ bỏ nội dung không còn hợp với giới tính, nhóm tuổi mới.
            if (item.Names.Count == 0)
                wanted.UnionWith(events.Where(e => current.Contains(e.Id) && (!newProfile || EventRules.IsOpen(e, gender, age))).Select(e => e.Id));
            var added = events.Where(e => wanted.Contains(e.Id) && !current.Contains(e.Id)).ToList();
            var removed = events.Where(e => current.Contains(e.Id) && !wanted.Contains(e.Id)).ToList();
            // Người đã có mà không chọn cập nhật thì chỉ lấy ảnh còn thiếu.
            var update = athlete == null || _updateExisting;
            if (update && added.Concat(removed).Where(e => _drawn.Contains(e.Id)).ToList() is { Count: > 0 } locked)
            {
                Report(ImportStatus.Error, $"Đã bốc thăm {Names(locked)} nên không đổi được danh sách. "
                    + "Nếu nội dung chưa thi, hãy bấm Reset bốc thăm trước.");
                continue;
            }

            // Đổi nhóm tuổi thì nội dung cùng tên chuyển theo, không cần kể ra.
            var moved = newProfile ? added.Select(EventNames.Short).Intersect(removed.Select(EventNames.Short)).ToHashSet() : [];
            if (Names(added, moved) is { Length: > 0 } more) notes.Add($"Thêm {more}.");
            if (Names(removed, moved) is { Length: > 0 } less) notes.Add($"Bỏ {less}.");
            var noImage = string.IsNullOrEmpty(athlete?.AnhDaiDien);
            if (!update && !noImage && HasNewImage("athletes", row, imageColumn, athlete!.AnhDaiDien)) notes.Add("Đổi ảnh.");
            if (!update && notes.Count > 0)
            {
                _result.CoTheCapNhat++;
                notes[0] = NotUpdated + notes[0];
                newProfile = false;
                added = [];
                removed = [];
            }

            var (changed, image) = update || noImage
                ? UseImage("athletes", row, imageColumn, $"ảnh VĐV {item.Name}", athlete?.AnhDaiDien) : (false, null);
            if (changed)
            {
                _result.AnhVdv++;
                notes.Insert(0, noImage ? "Thêm ảnh." : "Đổi ảnh.");
            }
            if (athlete == null)
            {
                athlete = new Athlete
                {
                    Id = Guid.NewGuid(), TeamId = team, HoTen = item.Name, NamSinh = birth, GioiTinh = gender, NhomTuoi = age
                };
                _db.Athletes.Add(athlete);
                _result.Vdv++;
                Report(ImportStatus.New, "");
            }
            else if (added.Count + removed.Count == 0 && !changed && !newProfile)
            {
                Report(ImportStatus.Existing, string.Join(" ", notes));
                continue;
            }
            else
            {
                if (newProfile) (athlete.GioiTinh, athlete.NhomTuoi) = (gender, age);
                _db.Registrations.RemoveRange(athlete.Registrations.Where(r => removed.Any(e => e.Id == r.EventId)).ToList());
                _result.VdvCapNhat++;
                Report(ImportStatus.Updated, string.Join(" ", notes));
            }

            if (image != null) athlete.AnhDaiDien = image;
            foreach (var e in added)
                _db.Registrations.Add(new Registration { Id = Guid.NewGuid(), AthleteId = athlete.Id, EventId = e.Id });
            _result.DangKyNoiDung += added.Count;
        }

        // Người đã rút hoặc đã sửa tên, năm sinh trên web vẫn còn bản cũ trong phần mềm.
        var units = rows.Where(r => r.Team != null).Select(r => r.Team!.Value).ToHashSet();
        var unitNames = _db.Teams.Local.ToDictionary(t => t.Id, t => t.Ten);
        _result.VdvNgoaiTep.AddRange(existing.Where(g => !counts.Contains(g.Key)).SelectMany(g => g)
            .Where(a => units.Contains(a.TeamId))
            .Select(a => $"{unitNames[a.TeamId]}: {a.HoTen}, {a.NamSinh}").Order(StringComparer.CurrentCultureIgnoreCase));
    }

    private static string Names(IEnumerable<CompetitionEvent> events, HashSet<string>? except = null) =>
        string.Join(", ", events.Select(EventNames.Short).Where(name => except?.Contains(name) != true));

    private static string GenderText(GioiTinh gender) => gender == GioiTinh.Nam ? "Nam" : "Nữ";

    // Tìm nội dung theo tên, chỉ trong các nội dung mà VĐV được thi.
    private sealed class EventCatalog(List<CompetitionEvent> events)
    {
        // Đúng tên đang dùng được ưu tiên. Sau đó mới tới tên trong tệp của bản web trước, rồi tên bài.
        private readonly ILookup<string, CompetitionEvent>[] _byName =
        [
            Names(events, EventNames.Short, EventNames.Full),
            Names(events, EventNames.OldShort, EventNames.Composed),
            Names(events, e => EventNames.Base(EventNames.Full(e))),
        ];

        private static ILookup<string, CompetitionEvent> Names(List<CompetitionEvent> events, params Func<CompetitionEvent, string>[] names) =>
            events.SelectMany(e => names.Select(name => EventKey(name(e))).Distinct().Select(key => (key, e))).ToLookup(x => x.key, x => x.e);

        public CompetitionEvent? Find(string name, GioiTinh gender, int age, out string error)
        {
            var key = EventKey(name);
            var matches = new List<CompetitionEvent>();
            foreach (var names in _byName)
            {
                var open = names[key].Where(e => EventRules.IsOpen(e, gender)).ToList();
                // Nội dung của đúng nhóm tuổi được ưu tiên hơn nội dung mở cho mọi nhóm tuổi.
                matches = open.Where(e => e.NhomTuoi == age).ToList();
                if (matches.Count == 0) matches = open.Where(e => e.NhomTuoi == 0).ToList();
                if (matches.Count > 0) break;
            }

            error = matches.Count switch
            {
                1 => "",
                > 1 => $"Có nhiều nội dung cùng tên \"{name}\".",
                _ when !_byName.Any(names => names.Contains(key)) => $"Không có nội dung \"{name}\".",
                _ => $"Nội dung \"{name}\" không có cho {GenderText(gender)} nhóm tuổi {age}.",
            };
            return matches.Count == 1 ? matches[0] : null;
        }
    }
}
