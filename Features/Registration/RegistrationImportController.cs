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
    public Task<IActionResult> Registration(IFormFile file, [FromQuery] bool updateExisting = false, [FromQuery] bool preview = false) =>
        Run(file, stream => _service.ImportAsync(stream, updateExisting, preview), "EventsChanged", "AthletesChanged", "TeamsChanged");

    [HttpPost("events")]
    public Task<IActionResult> Events(IFormFile file, [FromQuery] bool preview = false) =>
        Run(file, stream => _service.ImportEventsAsync(stream, preview), "EventsChanged");

    private async Task<IActionResult> Run(IFormFile file, Func<Stream, Task<RegistrationImportResult>> import, params string[] changes)
    {
        if (file == null || file.Length == 0) return BadRequest("Thiếu file Excel");
        try
        {
            await using var stream = file.OpenReadStream();
            var result = await import(stream);
            if (!result.XemTruoc) await Task.WhenAll(changes.Select(name => _hub.Clients.All.SendAsync(name)));
            return Ok(result);
        }
        catch (InvalidDataException ex)
        {
            return BadRequest(ex.Message);
        }
    }
}
