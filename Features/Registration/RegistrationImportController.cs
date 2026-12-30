using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using VovinamApi.Hubs;
using VovinamApi.Services;

namespace VovinamApi.Controllers;

// preview = true: đọc và kiểm tra tệp như lúc nhập thật, nhưng không ghi gì.
[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/import")]
public class RegistrationImportController : ControllerBase
{
    private readonly ExcelRegistrationImportService _service;
    private readonly IHubContext<MatchHub> _hub;

    public RegistrationImportController(ExcelRegistrationImportService service, IHubContext<MatchHub> hub)
    {
        _service = service;
        _hub = hub;
    }

    [HttpPost("registration")]
    public async Task<IActionResult> Registration(IFormFile file, [FromQuery] bool updateExisting = false, [FromQuery] bool preview = false)
    {
        if (file == null || file.Length == 0) return BadRequest("Thiếu file Excel");
        try
        {
            await using var stream = file.OpenReadStream();
            var result = await _service.ImportAsync(stream, updateExisting, preview);
            if (!result.XemTruoc)
                await Task.WhenAll(new[] { "EventsChanged", "AthletesChanged", "TeamsChanged" }.Select(name => _hub.Clients.All.SendAsync(name)));
            return Ok(result);
        }
        catch (InvalidDataException ex)
        {
            return BadRequest(ex.Message);
        }
    }
}
