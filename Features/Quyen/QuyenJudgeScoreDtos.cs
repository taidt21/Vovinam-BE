using System.ComponentModel.DataAnnotations;

namespace VovinamApi.DTOs;

public class QuyenJudgeScoreDto
{
    public Guid Id { get; set; }
    public Guid EventId { get; set; }
    public Guid? AthleteId { get; set; }
    public Guid? TeamId { get; set; }
    public string GiamKhaoId { get; set; } = string.Empty;
    public string TenGiamKhao { get; set; } = string.Empty;
    public decimal Diem { get; set; }
    public string? ChiTietJson { get; set; }
    public DateTime CapNhatLuc { get; set; }
}

public class QuyenJudgeScoreUpsertDto
{
    public string? CourtId { get; set; }
    public long? ReplayOf { get; set; }
    public Guid? OrderId { get; set; }
    public Guid EventId { get; set; }
    public Guid? AthleteId { get; set; }
    public Guid? TeamId { get; set; }
    public string GiamKhaoId { get; set; } = string.Empty;
    public string TenGiamKhao { get; set; } = string.Empty;
    [Range(typeof(decimal), "0", "100", ErrorMessage = "Điểm phải từ 0 đến 100.")] public decimal Diem { get; set; }
    public string? ChiTietJson { get; set; }
}

// Dùng chung cho cả 3 endpoint liên quan tới khoá (lấy danh sách, khoá,
// mở khoá) — chỉ cần đúng bộ khoá định danh 1 lượt quyền, không cần gì
// thêm.
public class QuyenScoreLockDto
{
    public Guid EventId { get; set; }
    public Guid? AthleteId { get; set; }
    public Guid? TeamId { get; set; }
}