using System.ComponentModel.DataAnnotations;

namespace VovinamApi.DTOs;

public class TeamDto
{
    public Guid Id { get; set; }
    public string Ten { get; set; } = string.Empty;
    public string? LogoUrl { get; set; }
    public int SoVdv { get; set; }
}

public class TeamUpsertDto
{
    [Required(ErrorMessage = "Hãy nhập tên đơn vị.")] public string Ten { get; set; } = string.Empty;
    public string? LogoUrl { get; set; }
}