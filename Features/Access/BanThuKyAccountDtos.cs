using System.ComponentModel.DataAnnotations;

namespace VovinamApi.DTOs;

// Trả về danh sách/từng tài khoản — CỐ Ý không có field mật khẩu/hash
// nào cả, kể cả đã băm cũng không lộ ra ngoài.
public class BanThuKyAccountDto
{
    public Guid Id { get; set; }
    public string Username { get; set; } = string.Empty;
    public string TenHienThi { get; set; } = string.Empty;
    public string? CourtId { get; set; }
}

public class BanThuKyAccountCreateDto
{
    internal const string NoName = "Hãy nhập tên hiển thị.";
    internal const int MinPassword = 8;
    internal const string ShortPassword = "Mật khẩu phải có ít nhất 8 ký tự.";

    [Required(ErrorMessage = "Hãy nhập tên đăng nhập."), MinLength(3, ErrorMessage = "Tên đăng nhập phải có ít nhất 3 ký tự.")] public string Username { get; set; } = string.Empty;
    [Required(ErrorMessage = "Hãy nhập mật khẩu."), MinLength(MinPassword, ErrorMessage = ShortPassword)] public string Password { get; set; } = string.Empty;
    [Required(ErrorMessage = NoName)] public string TenHienThi { get; set; } = string.Empty;
    [Required(ErrorMessage = "Phải gán sân cho tài khoản Bàn thư ký.")] public string CourtId { get; set; } = string.Empty;
}

public class BanThuKyAccountUpdateDto
{
    [Required(ErrorMessage = BanThuKyAccountCreateDto.NoName)] public string TenHienThi { get; set; } = string.Empty;
    [Required(ErrorMessage = "Phải gán sân cho tài khoản Bàn thư ký.")] public string CourtId { get; set; } = string.Empty;
    // Để trống = giữ nguyên mật khẩu cũ, điền vào = đổi mật khẩu mới.
    public string? PasswordMoi { get; set; }
}
