using System.Text.RegularExpressions;
using VovinamApi.Models;
using Match = System.Text.RegularExpressions.Match;

namespace VovinamApi.Services;

// Tên trong cơ sở dữ liệu chỉ là tên bài. Tên để hiển thị được ghép từ các cột còn lại.
// Quy tắc phải giống trang đăng ký trên web, vì tệp Excel nhận ra nội dung theo tên này.
internal static partial class EventNames
{
    // "Đối kháng Nam - dưới 42kg (trên 39kg)", "Đơn luyện Long hổ quyền Nữ", "Đồng đội Thập tự quyền Nam".
    internal static string Full(CompetitionEvent e)
    {
        var gender = e.GioiTinh switch { GioiTinhNoiDung.Nam => " Nam", GioiTinhNoiDung.Nu => " Nữ", _ => "" };
        if (e.Loai == LoaiNoiDung.DoiKhang)
            return "Đối kháng" + gender + (e.HangCan is null ? "" : " - " + Weight(e));

        // Song luyện, đa luyện đã tự nói lên hình thức thi.
        var form = OwnForm().IsMatch(e.Ten) ? "" : e.HinhThucThi == HinhThucThi.Doi ? "Đồng đội " : "Đơn luyện ";
        return form + e.Ten + gender;
    }

    // Cho chỗ đã biết giới tính và nhóm tuổi: "Đối kháng 45kg", "Long hổ quyền", "Thập tự quyền (đồng đội)".
    internal static string Short(CompetitionEvent e)
    {
        if (e.Loai == LoaiNoiDung.DoiKhang) return ("Đối kháng " + Weight(e)).Trim();
        if (e.HinhThucThi == HinhThucThi.CaNhan) return e.Ten;
        return e.Ten + (e.GioiTinh == GioiTinhNoiDung.HonHop ? " (đồng đội nam nữ)" : " (đồng đội)");
    }

    // "45kg", "trên 45kg", "dưới 42kg (trên 39kg)".
    internal static string Weight(CompetitionEvent e)
    {
        if (e.HangCan is not int kg) return "";
        var kind = e.KieuHangCan switch { KieuHangCan.Duoi => "dưới ", KieuHangCan.Tren => "trên ", _ => "" };
        return $"{kind}{kg}kg" + (e.CanTu is int from ? $" (trên {from}kg)" : "");
    }

    // "Đơn luyện Long hổ quyền Nữ" thành "Long hổ quyền".
    internal static string Base(string? name)
    {
        var text = string.Join(' ', (name ?? "").Normalize().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var bare = GenderAtEnd().Replace(FormAtStart().Replace(text, ""), "");
        return bare == "" ? text : bare;
    }

    // Tên kiểu cũ gộp cả hình thức thi, giới tính và hạng cân.
    internal static void SplitOld(CompetitionEvent e)
    {
        if (e.Loai == LoaiNoiDung.DoiKhang)
        {
            // Số cân nhập riêng khác với tên thì lấy theo tên, vì tên là thứ mọi người đang thấy.
            if (!ReadWeightInName(e, e.Ten, e.HangCan)) ReadWeightInName(e, e.Ten, null);
            e.Ten = "";
        }
        else e.Ten = Base(e.Ten);
    }

    // Đọc hạng cân từ tên. Truyền weight thì chỉ lấy chữ dưới, trên đứng ngay trước đúng số cân đó.
    internal static bool ReadWeightInName(CompetitionEvent e, string name, int? weight)
    {
        foreach (Match m in WeightInName().Matches(RegistrationWorkbook.EventKey(name)))
        {
            if (!int.TryParse(m.Groups["kg"].Value, out var kg) || (weight != null && weight != kg)) continue;
            SetWeight(e, m, kg);
            return true;
        }
        return false;
    }

    // Đọc ô hạng cân: "45", "45kg", "dưới 42kg", "dưới 42kg (trên 39kg)", "39-42kg", "trên 45kg".
    internal static bool ReadWeightCell(CompetitionEvent e, string cell)
    {
        var m = WeightCell().Match(RegistrationWorkbook.EventKey(cell));
        if (!m.Success || !int.TryParse(m.Groups["kg"].Value, out var kg)) return false;
        SetWeight(e, m, kg);
        return true;
    }

    private static void SetWeight(CompetitionEvent e, Match m, int kg)
    {
        var low = m.Groups["low"].Success ? m.Groups["low"] : m.Groups["above"];
        e.HangCan = kg;
        e.KieuHangCan = m.Groups["kind"].Value == "tren" ? KieuHangCan.Tren
            : m.Groups["kind"].Success || low.Success ? KieuHangCan.Duoi : KieuHangCan.Dung;
        e.CanTu = e.KieuHangCan == KieuHangCan.Duoi && int.TryParse(low.Value, out var from) ? from : null;
    }

    private const RegexOptions Vietnamese = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    [GeneratedRegex(@"^(?:song|đa) luyện", Vietnamese)]
    private static partial Regex OwnForm();

    [GeneratedRegex(@"^(?:đơn luyện|(?:quyền )?đồng đội)\s+", Vietnamese)]
    private static partial Regex FormAtStart();

    [GeneratedRegex(@"(?<!việt)\s+(?:nam nữ|nam|nữ)$", Vietnamese)]
    private static partial Regex GenderAtEnd();

    // Hai mẫu dưới đọc chuỗi đã bỏ dấu và khoảng trắng: "duoi42kgtren39kg", "39-42kg".
    // Khoảng cân cần từ hai chữ số, để "nhóm 2 - 45kg" không thành 2 đến 45kg.
    [GeneratedRegex(@"(?:(?<![\d.,])(?<low>\d{2,3})-)?(?<kind>duoi|tren)?(?<![\d.,])(?<kg>\d{1,3})kg(?:tren(?<above>\d{1,3})kg)?")]
    private static partial Regex WeightInName();

    [GeneratedRegex(@"^(?:(?<low>\d{2,3})-|(?<kind>duoi|tren))?(?<kg>\d{1,3})(?:kg)?(?:tren(?<above>\d{1,3})(?:kg)?)?$")]
    private static partial Regex WeightCell();
}
