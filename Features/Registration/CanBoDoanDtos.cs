namespace VovinamApi.DTOs;

public class CanBoDoanDto
{
    public Guid Id { get; set; }
    public string HoTen { get; set; } = string.Empty;
    public string VaiTro { get; set; } = string.Empty;
    public string? AnhDaiDien { get; set; }
    public Guid TeamId { get; set; }
    public string TeamTen { get; set; } = string.Empty;
}

public class CanBoDoanUpsertDto
{
    public string HoTen { get; set; } = string.Empty;
    public string VaiTro { get; set; } = string.Empty;
    public Guid TeamId { get; set; }
}
