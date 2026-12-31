using System.Globalization;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Models;
using static VovinamApi.Services.RegistrationWorkbook;

namespace VovinamApi.Services;

public partial class ExcelRegistrationImportService
{
    private static readonly string[] EventSheets = ["Nội dung", "Nội dung thi", "Nội dung thi đấu"];

    // Thêm nội dung chưa có, cập nhật tên, số người và thời gian của nội dung đã có, không xóa nội dung nào.
    private async Task<List<CompetitionEvent>> ImportEvents(IXLWorksheet? ws)
    {
        var events = await _db.Events.ToListAsync();
        if (ws is null) return events;

        var headers = HeaderMap.Create(ws);
        var kindColumn = headers.Require("Loại");
        var nameColumn = headers.Require("Tên nội dung", "Tên");
        var genderColumn = headers.Require("Giới tính");
        var ageColumn = headers.Require("Nhóm tuổi", "Mã nhóm tuổi");
        var formColumn = headers.Find("Hình thức thi", "Hình thức");
        var weightColumn = headers.Find("Hạng cân", "Hạng cân (kg)");
        var minColumn = headers.Find("Số người tối thiểu");
        var maxColumn = headers.Find("Số người tối đa");
        var timeColumn = headers.Find("Thời gian tham chiếu", "Thời gian tham chiếu (giây)", "Thời gian bài", "Thời gian");

        var known = new Dictionary<(string Name, int Age), CompetitionEvent>();
        foreach (var e in events) known.TryAdd(Key(e), e);
        var seen = new Dictionary<(string Name, int Age), int>();
        // Tệp của bản web trước chỉ ghi tên bài nên nhiều dòng trùng tên. Các dòng đó dùng tên ghép để phân biệt.
        var ambiguous = ws.RowsUsed().Skip(1)
            .GroupBy(row => (EventKey(CellText(row, nameColumn)), ParseAge(CellText(row, ageColumn))),
                row => (Plain(CellText(row, genderColumn)), formColumn is int c && Plain(CellText(row, c)) is "dongdoi" or "doi"))
            .Where(g => g.Distinct().Count() > 1).Select(g => g.Key).ToHashSet();

        foreach (var row in ws.RowsUsed().Skip(1))
        {
            string Text(int? column) => column is int c ? CellText(row, c) : "";
            var (kind, name, gender, age, form, weight) = (Text(kindColumn), Text(nameColumn), Text(genderColumn),
                Text(ageColumn), Text(formColumn), Text(weightColumn));
            if (string.Concat(kind, name, gender, age, form, weight) == "") continue;

            var errors = new List<string>();
            int? Number(int? column, string label)
            {
                var text = Text(column);
                if (text == "") return null;
                if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return n;
                errors.Add($"{label} \"{text}\" phải là số.");
                return null;
            }

            var e = new CompetitionEvent { Id = Guid.NewGuid(), Ten = name };
            if (Plain(kind) == "doikhang") e.Loai = LoaiNoiDung.DoiKhang;
            else if (Plain(kind) != "quyen") errors.Add($"Loại \"{kind}\" không hợp lệ, chỉ nhận Quyền hoặc Đối kháng.");

            if (Plain(gender) is "honhop" or "namnu") e.GioiTinh = GioiTinhNoiDung.HonHop;
            else if (ParseGender(gender) is GioiTinh g)
                e.GioiTinh = g == GioiTinh.Nam ? GioiTinhNoiDung.Nam : GioiTinhNoiDung.Nu;
            else errors.Add($"Giới tính \"{gender}\" không hợp lệ, chỉ nhận Nam, Nữ hoặc Hỗn hợp.");

            if (Plain(form) is "dongdoi" or "doi") e.HinhThucThi = HinhThucThi.Doi;
            else if (Plain(form) is not ("" or "canhan")) errors.Add($"Hình thức thi \"{form}\" không hợp lệ, chỉ nhận Cá nhân hoặc Đồng đội.");

            e.NhomTuoi = ParseAge(age);
            if (e.NhomTuoi == 0 && Plain(age) != "honhop") errors.Add($"Nhóm tuổi \"{age}\" không hợp lệ, chỉ nhận 1, 2, 3, 4 hoặc Hỗn hợp.");

            if (e.Loai == LoaiNoiDung.DoiKhang)
            {
                if (weight == "") EventNames.ReadWeightInName(e, name, null);
                else if (!EventNames.ReadWeightCell(e, weight))
                    errors.Add($"Không đọc được hạng cân \"{weight}\". Hãy ghi như 45kg, trên 45kg, dưới 42kg hoặc dưới 42kg (trên 39kg).");
                // Tệp cũ ghi số cân ở cột riêng, còn chữ dưới, trên nằm trong tên.
                else if (e.KieuHangCan == KieuHangCan.Dung) EventNames.ReadWeightInName(e, name, e.HangCan);
            }
            e.SoNguoiToiThieu = Number(minColumn, "Số người tối thiểu");
            e.SoNguoiToiDa = Number(maxColumn, "Số người tối đa");
            e.ThoiGianBaiGiay = Number(timeColumn, "Thời gian tham chiếu");

            if (errors.Count == 0) errors = EventRules.Check(e);
            var key = Key(e);
            if (e.Loai == LoaiNoiDung.Quyen && e.Ten != "" && ambiguous.Contains((EventKey(name), e.NhomTuoi))) e.Ten = EventNames.Composed(e);
            if (errors.Count == 0 && seen.TryGetValue(key, out var first)) errors.Add($"Trùng với dòng {first}.");
            if (errors.Count == 0 && e.Loai == LoaiNoiDung.Quyen
                && events.Any(x => x.NhomTuoi == e.NhomTuoi && Key(x) != key && EventKey(EventNames.Full(x)) == EventKey(e.Ten)))
                errors.Add("Nhóm tuổi này đã có nội dung khác cùng tên. Hãy ghi tên rõ hơn.");

            var status = ImportStatus.Error;
            var note = string.Join(" ", errors);
            if (errors.Count == 0 && known.TryGetValue(key, out var old))
            {
                // Ô trống là không ghi gì, giữ số đang có. Muốn bỏ thì ghi 0.
                if (Text(minColumn) == "") e.SoNguoiToiThieu = old.SoNguoiToiThieu;
                if (Text(maxColumn) == "") e.SoNguoiToiDa = old.SoNguoiToiDa;
                if (Text(timeColumn) == "") e.ThoiGianBaiGiay = old.ThoiGianBaiGiay;
                (status, note) = UpdateEvent(old, e);
                e = old;
            }
            else if (errors.Count == 0)
            {
                status = ImportStatus.New;
                _result.NoiDungMoi++;
                events.Add(e);
                _db.Events.Add(e);
                // Ghi từng nội dung để giữ thứ tự như trong tệp. Ghi theo lô thì EF tự sắp lại theo mã.
                if (!_result.XemTruoc) await _db.SaveChangesAsync();
            }

            // Dòng lỗi, kể cả lỗi khi ghép với dữ liệu cũ, không giữ chỗ của dòng hợp lệ sau.
            if (status != ImportStatus.Error) seen.Add(key, row.RowNumber());
            _result.DongNoiDung.Add(new EventImportRow(row.RowNumber(),
                errors.Count == 0 ? EventNames.Full(e) : name == "" ? string.Join(" ", kind, gender, weight).Trim() : name,
                errors.Count == 0 ? EventRules.AgeText(e.NhomTuoi) : age,
                EventRules.SizeText(e), e.ThoiGianBaiGiay is int s ? $"{s} giây" : "", status, note));
        }

        foreach (var e in known.Where(x => !seen.ContainsKey(x.Key)).Select(x => x.Value))
            _result.NoiDungNgoaiTep.Add($"{EventNames.Full(e)} ({EventRules.AgeText(e.NhomTuoi)})");
        return events;
    }

    // Trùng khi cùng nhóm tuổi, loại, tên bài, hình thức, giới tính và hạng cân, dù tên ghi dài ngắn khác nhau.
    private static (string Name, int Age) Key(CompetitionEvent e) => (EventKey(EventNames.Composed(e)), e.NhomTuoi);

    private (string Status, string Note) UpdateEvent(CompetitionEvent old, CompetitionEvent file)
    {
        var changes = new List<string>();
        void Compare(string label, string before, string after)
        {
            if (before != after) changes.Add($"{label}: {(before == "" ? "chưa đặt" : before)} → {(after == "" ? "bỏ trống" : after)}");
        }
        Compare("Tên", old.Ten, file.Ten);
        Compare("Số người", EventRules.SizeText(old), EventRules.SizeText(file));
        Compare("Thời gian", $"{old.ThoiGianBaiGiay}", $"{file.ThoiGianBaiGiay}");
        if (changes.Count == 0) return (ImportStatus.Existing, "");

        var note = string.Join(", ", changes) + ".";
        if (_drawn.Contains(old.Id)) return (ImportStatus.Existing, note + " Đã bốc thăm nên không sửa.");
        if (EventRules.Check(file) is { Count: > 0 } errors) return (ImportStatus.Error, string.Join(" ", errors));
        if (!_updateExisting)
        {
            _result.CoTheCapNhat++;
            return (ImportStatus.Existing, NotUpdated + note);
        }
        (old.Ten, old.SoNguoiToiThieu, old.SoNguoiToiDa, old.ThoiGianBaiGiay) =
            (file.Ten, file.SoNguoiToiThieu, file.SoNguoiToiDa, file.ThoiGianBaiGiay);
        _result.NoiDungCapNhat++;
        return (ImportStatus.Updated, note);
    }

    // Đội là các VĐV cùng đơn vị đăng ký cùng một nội dung đồng đội.
    private void CheckTeamSizes(List<CompetitionEvent> events)
    {
        var teams = _db.Teams.Local.ToDictionary(t => t.Id, t => t.Ten);
        var athletes = _db.Athletes.Local.ToDictionary(a => a.Id, a => a.TeamId);
        var sizes = _db.Registrations.Local.ToLookup(r => r.EventId, r => athletes[r.AthleteId]);
        var problems = events.Where(e => e.SoNguoiToiThieu != null || e.SoNguoiToiDa != null)
            .SelectMany(e => sizes[e.Id].GroupBy(team => team).Select(team => (Event: e, Team: teams[team.Key], Count: team.Count())))
            .Where(x => x.Count < x.Event.SoNguoiToiThieu || x.Count > x.Event.SoNguoiToiDa)
            .OrderBy(x => x.Team, StringComparer.CurrentCultureIgnoreCase);
        foreach (var (e, team, count) in problems)
            _result.DoiHinh.Add($"{team}: {EventNames.Full(e)}, {EventRules.AgeText(e.NhomTuoi)} có {count} người, cần {EventRules.SizeText(e)}.");
    }
}
