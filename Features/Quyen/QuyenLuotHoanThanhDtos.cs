namespace VovinamApi.DTOs;

public class QuyenLuotHoanThanhDto
{
    public Guid EventId { get; set; }
    public Guid? AthleteId { get; set; }
    public Guid? TeamId { get; set; }
    public string LyDo { get; set; } = "hoan_thanh";
}

public record ReplayQuyenDto(string CourtId, Guid EventId, Guid? AthleteId, Guid? TeamId, long CapNhatLuc);

public class QuyenLuotHoanThanhUpsertDto
{
    public string? CourtId { get; set; }
    public long? CapNhatLuc { get; set; }
    public Guid EventId { get; set; }
    public Guid? AthleteId { get; set; }
    public Guid? TeamId { get; set; }
    public string LyDo { get; set; } = "hoan_thanh";
}
