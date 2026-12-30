using System.ComponentModel.DataAnnotations;

namespace VovinamApi.DTOs;

public class EventDto
{
    public Guid Id { get; set; }
    public string Ten { get; set; } = string.Empty; // chỉ tên bài quyền, đối kháng để trống
    public string TenDayDu { get; set; } = string.Empty; // ghép sẵn để hiển thị
    public string TenNgan { get; set; } = string.Empty; // cho chỗ đã biết giới tính và nhóm tuổi
    public string Loai { get; set; } = string.Empty;
    public string GioiTinh { get; set; } = string.Empty;
    public string HinhThucThi { get; set; } = string.Empty;
    public int NhomTuoi { get; set; }
    public string KieuHangCan { get; set; } = string.Empty;
    public int? HangCan { get; set; }
    public int? CanTu { get; set; }
    public int? ThoiGianBaiGiay { get; set; }
    public int? SoNguoiToiThieu { get; set; }
    public int? SoNguoiToiDa { get; set; }
    public bool DaBocTham { get; set; }
    public bool DaThi { get; set; } // đang hoặc đã thi, không bốc thăm lại được
}

public class EventUpsertDto
{
    public string? Ten { get; set; }
    [Required(ErrorMessage = "Hãy chọn loại nội dung.")] public string Loai { get; set; } = string.Empty;
    [Required(ErrorMessage = "Hãy chọn giới tính.")] public string GioiTinh { get; set; } = string.Empty;
    public string HinhThucThi { get; set; } = "ca_nhan";
    public int NhomTuoi { get; set; }
    public string KieuHangCan { get; set; } = "dung";
    public int? HangCan { get; set; }
    public int? CanTu { get; set; }
    public int? ThoiGianBaiGiay { get; set; }
    public int? SoNguoiToiThieu { get; set; }
    public int? SoNguoiToiDa { get; set; }
}