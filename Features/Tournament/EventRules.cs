using VovinamApi.Models;

namespace VovinamApi.Services;

// Quy tắc của một nội dung thi, dùng chung cho nhập tay và nhập Excel. Giống trang cấu hình trên web.
internal static class EventRules
{
    // Bỏ các trường không thuộc loại nội dung này, rồi trả về các lỗi còn lại.
    internal static List<string> Check(CompetitionEvent e)
    {
        var team = e.Loai == LoaiNoiDung.Quyen && e.HinhThucThi == HinhThucThi.Doi;
        if (e.Loai == LoaiNoiDung.DoiKhang)
        {
            e.Ten = "";
            e.HinhThucThi = HinhThucThi.CaNhan;
            e.ThoiGianBaiGiay = null;
        }
        else
        {
            e.Ten = EventNames.Clean(e.Ten);
            e.KieuHangCan = KieuHangCan.Dung;
            e.HangCan = e.CanTu = null;
        }
        if (e.KieuHangCan != KieuHangCan.Duoi) e.CanTu = null;
        if (!team) e.SoNguoiToiThieu = e.SoNguoiToiDa = null;
        // Số 0 nghĩa là không giới hạn thời gian, hoặc chưa đặt số người.
        if (e.ThoiGianBaiGiay == 0) e.ThoiGianBaiGiay = null;
        if (e.SoNguoiToiThieu == 0) e.SoNguoiToiThieu = null;
        if (e.SoNguoiToiDa == 0) e.SoNguoiToiDa = null;

        var errors = new List<string>();
        if (e.Loai == LoaiNoiDung.DoiKhang)
        {
            if (e.HangCan is null or 0) errors.Add("Đối kháng phải có hạng cân.");
            else if (e.CanTu >= e.HangCan) errors.Add("Mức cân thấp nhất phải nhỏ hơn hạng cân.");
        }
        else if (e.Ten == "") errors.Add("Thiếu tên nội dung.");
        else if (e.Ten.Contains(';')) errors.Add("Tên nội dung không được chứa dấu chấm phẩy.");

        if (!team && e.GioiTinh == GioiTinhNoiDung.HonHop)
            errors.Add("Hãy chọn giới tính Nam hoặc Nữ. Chỉ quyền đồng đội mới có hỗn hợp.");
        if (e.NhomTuoi is < 0 or > 4) errors.Add("Nhóm tuổi chỉ nhận 1, 2, 3, 4 hoặc hỗn hợp.");
        else if (!team && e.NhomTuoi == 0) errors.Add("Hãy chọn nhóm tuổi. Chỉ quyền đồng đội mới có hỗn hợp.");

        if (new[] { e.HangCan, e.CanTu, e.ThoiGianBaiGiay, e.SoNguoiToiThieu, e.SoNguoiToiDa }.Any(n => n is < 0 or > 9999))
            errors.Add("Số cân, số người và thời gian phải là số dương, không quá 9999.");
        else if (e.SoNguoiToiThieu != e.SoNguoiToiDa) errors.Add($"Số người mỗi đội phải là một số cố định, đang ghi {SizeText(e)}.");
        return errors;
    }

    internal static bool IsOpen(CompetitionEvent e, GioiTinh gender) => e.GioiTinh == GioiTinhNoiDung.HonHop
        || e.GioiTinh == (gender == GioiTinh.Nam ? GioiTinhNoiDung.Nam : GioiTinhNoiDung.Nu);

    internal static bool IsOpen(CompetitionEvent e, GioiTinh gender, int age) =>
        IsOpen(e, gender) && (e.NhomTuoi == age || e.NhomTuoi == 0);

    // Mỗi VĐV chỉ thi một nội dung đối kháng. Trả về câu báo lỗi nếu danh sách có nhiều hơn, còn không thì null.
    internal static string? OneFightError(IEnumerable<CompetitionEvent> events)
    {
        var fights = events.Where(e => e.Loai == LoaiNoiDung.DoiKhang).Select(EventNames.Short).Order().ToList();
        return fights.Count < 2 ? null : $"Mỗi VĐV chỉ được thi 1 nội dung đối kháng, đang có {string.Join(", ", fights)}.";
    }

    internal static string AgeText(int age) => age == 0 ? "Nhóm tuổi hỗn hợp" : $"Nhóm tuổi {age}";

    // "5 người", trống khi chưa đặt. Khoảng "4–6 người" chỉ còn ở dữ liệu cũ hoặc trong câu báo lỗi.
    internal static string SizeText(CompetitionEvent e) => (e.SoNguoiToiThieu, e.SoNguoiToiDa) switch
    {
        (int min, int max) => min == max ? $"{min} người" : $"{min}–{max} người",
        (int min, null) => $"ít nhất {min} người",
        (null, int max) => $"tối đa {max} người",
        _ => "",
    };
}
