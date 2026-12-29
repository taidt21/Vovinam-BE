using ClosedXML.Excel;
using System.Globalization;
using System.Text;
using VovinamApi.Models;

namespace VovinamApi.Services;

internal static class RegistrationWorkbook
{
    internal static XLWorkbook OpenWorkbook(Stream stream)
    {
        try { return new XLWorkbook(stream); }
        catch (Exception ex)
        {
            throw new InvalidDataException("Không đọc được file. Hãy chọn đúng file Excel đuôi .xlsx.", ex);
        }
    }

    internal static IXLWorksheet? GetSheet(XLWorkbook wb, params string[] names)
    {
        var normalizedNames = names.Select(x => Normalize(x)).ToHashSet();
        return wb.Worksheets.FirstOrDefault(ws => normalizedNames.Contains(Normalize(ws.Name)));
    }

    internal static Guid? FindTeam(string nameOrCode, Dictionary<string, Guid> teams)
    {
        var key = Identity(nameOrCode);
        return teams.TryGetValue(key, out var id) ? id : null;
    }

    internal static string CellText(IXLRow row, int column)
        => Clean(row.Cell(column).GetFormattedString());

    internal static int ParseYear(string value) =>
        value.Length == 4 && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var year)
        && year >= 1970 && year <= DateTime.Now.Year ? year : 0;

    internal static int ParseAge(string value)
    {
        var text = Identity(value);
        if (text.StartsWith("nhóm tuổi ") || text.StartsWith("nhom tuoi ")) text = text["nhóm tuổi ".Length..];
        return text.Length == 1 && text[0] is >= '1' and <= '4' ? text[0] - '0' : 0;
    }

    internal static string Identity(string value) =>
        string.Join(" ", value.Normalize().ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    internal static string EventKey(string value) =>
        Normalize(value.Replace('−', '-').Replace('–', '-').Replace('—', '-'), true);

    internal static GioiTinh? ParseGender(string value)
    {
        return Identity(value) switch
        {
            "nam" => GioiTinh.Nam,
            "nu" or "nữ" => GioiTinh.Nu,
            _ => null
        };
    }

    internal static string? NormalizeRole(string value)
    {
        var text = Normalize(value);
        if (text.Contains("truongdoan")) return "truong_doan";
        if (text == "hlv" || text.Contains("huanluyenvien")) return "huan_luyen_vien";
        return null;
    }

    internal static IEnumerable<string> SplitEventNames(string value)
        => value.Split([';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    internal static string AthleteKey(Guid teamId, string name, int birthYear)
        => $"{teamId:N}|{Identity(name)}|{birthYear}";

    internal static string StaffKey(Guid teamId, string name, string role)
        => $"{teamId:N}|{Identity(name)}|{NormalizeRole(role) ?? Normalize(role)}";

    internal static string Clean(string? value) => (value ?? "").Trim();

    // Chỉ còn chữ không dấu và số, để so tên cột và các lựa chọn cố định.
    internal static string Plain(string value) => Normalize(value);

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

    internal sealed class HeaderMap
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
