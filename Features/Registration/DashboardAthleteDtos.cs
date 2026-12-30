using System.ComponentModel.DataAnnotations;

namespace VovinamApi.DTOs;

public class DashboardAthleteDto
{
    public Guid Id { get; set; }
    public string HoTen { get; set; } = string.Empty;
    public int NamSinh { get; set; }
    public string GioiTinh { get; set; } = string.Empty;
    public int NhomTuoi { get; set; }
    public string? AnhDaiDien { get; set; }
    public Guid TeamId { get; set; }
    public List<Guid> EventIds { get; set; } = new();
}

public class DashboardAthleteUpsertDto
{
    [Required(ErrorMessage = "Hãy nhập họ tên VĐV.")] public string HoTen { get; set; } = string.Empty;
    [Range(1970, 2100, ErrorMessage = "Năm sinh phải từ 1970 trở đi.")] public int NamSinh { get; set; }
    [Required(ErrorMessage = "Hãy chọn giới tính.")] public string GioiTinh { get; set; } = string.Empty;
    [Range(1, 4, ErrorMessage = "Nhóm tuổi của VĐV phải là 1, 2, 3 hoặc 4.")] public int NhomTuoi { get; set; }
    [MaxLength(2048, ErrorMessage = "Địa chỉ ảnh quá dài.")] public string? AnhDaiDien { get; set; }
    public Guid TeamId { get; set; }
    public List<Guid> EventIds { get; set; } = new();
}