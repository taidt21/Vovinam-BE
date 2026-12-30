using System.ComponentModel.DataAnnotations;

namespace VovinamApi.DTOs;

public class TrongTaiDto
{
    public Guid Id { get; set; }
    public string HoTen { get; set; } = string.Empty;
    public string? CourtId { get; set; }
    public int? ThuTuGiamDinh { get; set; }
    public string? DonVi { get; set; }
    public string? AnhDaiDien { get; set; }
    public bool DaChonThietBi { get; set; }
}

public class TrongTaiCreateDto
{
    public const string Position = "Vị trí giám định phải từ 1 đến 5.";
    [Required(ErrorMessage = "Hãy nhập họ tên trọng tài.")] public string HoTen { get; set; } = string.Empty;
    public string? CourtId { get; set; }
    [Range(1, 5, ErrorMessage = Position)] public int? ThuTuGiamDinh { get; set; }
    public string? DonVi { get; set; }
}

// Chỉ đổi những trường có trong yêu cầu. Trang in thẻ sửa đơn vị trong lúc thư ký chuyển sân
// thì không được đưa trọng tài về sân cũ.
public class TrongTaiUpdateDto
{
    private string? _courtId, _donVi;
    private int? _position;

    public string? HoTen { get; set; }
    public string? CourtId { get => _courtId; set { _courtId = value; HasCourt = true; } }
    [Range(1, 5, ErrorMessage = TrongTaiCreateDto.Position)]
    public int? ThuTuGiamDinh { get => _position; set { _position = value; HasPosition = true; } }
    public string? DonVi { get => _donVi; set { _donVi = value; HasUnit = true; } }

    internal bool HasCourt { get; private set; }
    internal bool HasPosition { get; private set; }
    internal bool HasUnit { get; private set; }
}
