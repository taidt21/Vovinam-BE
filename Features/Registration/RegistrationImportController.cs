using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using VovinamApi.Hubs;
using VovinamApi.Services;

namespace VovinamApi.Controllers;

[ApiController]
[Route("api/import")]
public class RegistrationImportController : ControllerBase
{
    private readonly ExcelRegistrationImportService _service;
    public RegistrationImportController(ExcelRegistrationImportService service) => _service = service;

    [Authorize(Roles = "Admin")]
    [HttpPost("registration")]
    public async Task<IActionResult> Import(IFormFile file, [FromServices] IHubContext<MatchHub> hub, [FromQuery] bool updateExisting = false)
    {
        if (file == null || file.Length == 0) return BadRequest("Thiếu file Excel");
        try
        {
            await using var stream = file.OpenReadStream();
            var result = await _service.ImportAsync(stream, updateExisting);
            await Task.WhenAll(hub.Clients.All.SendAsync("AthletesChanged"), hub.Clients.All.SendAsync("TeamsChanged"));
            return Ok(result);
        }
        catch (InvalidDataException ex)
        {
            return BadRequest(ex.Message);
        }
    }
}
