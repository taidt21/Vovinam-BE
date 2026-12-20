using Microsoft.AspNetCore.Mvc;
using VovinamApi.Services;

namespace VovinamApi.Controllers;

internal static class CommandResponse
{
    internal static ActionResult ToResponse<T>(this CommandResult<T> result, Func<T, ActionResult> success)
        where T : notnull => result.Error switch
        {
            null => success(result.Value!),
            CommandError.Invalid => new BadRequestObjectResult(result.Message),
            CommandError.Missing => new NotFoundResult(),
            CommandError.Conflict => new ConflictObjectResult(result.Message),
            _ => throw new InvalidOperationException(),
        };
}
