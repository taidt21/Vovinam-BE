namespace VovinamApi.Models;

public enum LoaiNoiDung
{
    Quyen,
    DoiKhang,
}

public enum HinhThucThi
{
    CaNhan,
    Doi,
}

public enum GioiTinhNoiDung
{
    Nam,
    Nu,
    HonHop,
}

public enum KieuHangCan
{
    Dung,
    Duoi,
    Tren,
}

// Mỗi thông tin một cột. Tên để hiển thị lấy qua EventNames.
public class CompetitionEvent
{
    public Guid Id { get; set; }

    // Tên quyền đúng như ban tổ chức ghi, VD "Đơn luyện Long hổ quyền Nữ". Đối kháng để trống vì đã xác định bằng giới tính và hạng cân.
    public string Ten { get; set; } = string.Empty;
    public LoaiNoiDung Loai { get; set; }
    public GioiTinhNoiDung GioiTinh { get; set; } // hỗn hợp chỉ có ở quyền đồng đội
    public HinhThucThi HinhThucThi { get; set; } = HinhThucThi.CaNhan;
    public int NhomTuoi { get; set; } // 0 là hỗn hợp, chỉ có ở quyền đồng đội

    // Chỉ đối kháng. CanTu là mức cân thấp nhất của hạng "dưới", VD "dưới 42kg (trên 39kg)".
    public KieuHangCan KieuHangCan { get; set; }
    public int? HangCan { get; set; }
    public int? CanTu { get; set; }

    public int? ThoiGianBaiGiay { get; set; } // chỉ quyền, trống là không giới hạn

    // Chỉ quyền đồng đội, trống là chưa đặt. Số người mỗi đội là cố định nên hai cột luôn bằng nhau,
    // giữ hai cột vì dữ liệu cũ và tệp Excel từ web có đủ hai cột.
    public int? SoNguoiToiThieu { get; set; }
    public int? SoNguoiToiDa { get; set; }

    public ICollection<Registration> Registrations { get; set; } = new List<Registration>();
}