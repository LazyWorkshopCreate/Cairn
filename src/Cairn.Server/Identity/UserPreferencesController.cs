using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Cairn.Server.Identity;

[ApiController, Authorize, Route("v1/preferences")]
public sealed class UserPreferencesController(UserPreferenceService preferences) : ControllerBase
{
    private Guid ActorId => RequestSourceAttribution.FromPrincipal(User).ActorId;

    [HttpGet("tasks-list"), EnableRateLimiting("task-read"), ResponseCache(NoStore = true)]
    public async Task<IActionResult> GetTasksList(CancellationToken ct)
        => Ok(await preferences.GetTasksListAsync(ActorId, ct));

    [HttpPut("tasks-list"), BrowserAntiforgery, EnableRateLimiting("task-write"), RequestSizeLimit(8192)]
    public async Task<IActionResult> PutTasksList([FromBody] JsonElement body, CancellationToken ct)
        => Ok(await preferences.SaveTasksListAsync(ActorId, body, ct));

    [HttpDelete("tasks-list"), BrowserAntiforgery, EnableRateLimiting("task-write")]
    public async Task<IActionResult> DeleteTasksList(CancellationToken ct)
        => Ok(await preferences.ResetTasksListAsync(ActorId, ct));
}
