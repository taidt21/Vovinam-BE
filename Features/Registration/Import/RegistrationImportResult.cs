namespace VovinamApi.Services;

// Kết quả của một lần nhập, hoặc của lần xem trước chưa ghi gì.
public sealed class RegistrationImportResult
{
    public bool XemTruoc { get; init; }

    public int NoiDungMoi { get; set; }
    public int NoiDungCapNhat { get; set; }
    public int DonVi { get; set; } // số đơn vị có trong tệp
    public int DonViMoi { get; set; }
    public int LogoDonVi { get; set; }
    public int CanBo { get; set; }
    public int CanBoCapNhat { get; set; }
    public int AnhCanBo { get; set; }
    public int Vdv { get; set; }
    public int VdvCapNhat { get; set; }
    public int AnhVdv { get; set; }
    public int DangKyNoiDung { get; set; }

    // Số dòng khác với phần mềm nhưng chưa sửa vì người dùng không chọn cập nhật.
    public int CoTheCapNhat { get; set; }

    public List<EventImportRow> DongNoiDung { get; } = [];
    public List<AthleteImportRow> DongVdv { get; } = [];
    public List<string> NoiDungNgoaiTep { get; } = []; // phần mềm có mà tệp không có
    public List<string> DonViNgoaiTep { get; } = [];
    public List<string> VdvNgoaiTep { get; } = []; // chỉ tính các đơn vị có trong tệp
    public List<string> DoiHinh { get; } = []; // đội thiếu hoặc thừa người
    public List<string> DonViTrung { get; } = []; // tên đã có ở dòng trên nên gộp làm một đơn vị
    public List<string> CanhBao { get; } = []; // dòng lỗi ở sheet cán bộ
    public List<string> CanhBaoAnh { get; } = [];
}

public static class ImportStatus
{
    public const string New = "moi";
    public const string Updated = "cap_nhat";
    public const string Existing = "da_co";
    public const string Error = "loi";
}

public sealed record EventImportRow(int Dong, string Ten, string NhomTuoi, string SoNguoi, string ThoiGian,
    string TrangThai, string GhiChu);

public sealed record AthleteImportRow(int Dong, string DonVi, string HoTen, string NamSinh, string GioiTinh,
    string NhomTuoi, List<string> NoiDung, bool CoAnh, string TrangThai, string GhiChu);
