using System.ComponentModel.DataAnnotations;

namespace VovinamApi.DTOs;

public class TournamentDto
{
    public Guid Id { get; set; }
    public string Ten { get; set; } = string.Empty;
    public int SoSan { get; set; }
    public bool ChoPhepHiepPhu { get; set; }
    public int HeSoVang { get; set; }
    public int HeSoBac { get; set; }
    public int HeSoDong { get; set; }
    public bool ChoPhepDongHangBaQuyen { get; set; }
    public double CuaSoDongThuanGiay { get; set; }
    public string TieuDeThe { get; set; } = string.Empty;
}

// Trường không gửi lên thì giữ nguyên, để hai người sửa hai mục khác nhau không ghi đè lên nhau.
public class TournamentUpsertDto
{
    private const string Medal = "Hệ số huy chương phải từ 0 đến 1000.";
    [RegularExpression(@"[\s\S]*\S[\s\S]*", ErrorMessage = "Hãy nhập tên giải.")] public string? Ten { get; set; }
    [Range(1, 50, ErrorMessage = "Số sân phải từ 1 đến 50.")] public int? SoSan { get; set; }
    public bool? ChoPhepHiepPhu { get; set; }
    [Range(0, 1000, ErrorMessage = Medal)] public int? HeSoVang { get; set; }
    [Range(0, 1000, ErrorMessage = Medal)] public int? HeSoBac { get; set; }
    [Range(0, 1000, ErrorMessage = Medal)] public int? HeSoDong { get; set; }
    public bool? ChoPhepDongHangBaQuyen { get; set; }
    [Range(0.5, 5.0, ErrorMessage = "Thời gian đồng thuận phải từ 0,5 đến 5 giây.")] public double? CuaSoDongThuanGiay { get; set; }
    [MaxLength(500, ErrorMessage = "Tiêu đề thẻ không được quá 500 ký tự.")] public string? TieuDeThe { get; set; }
}