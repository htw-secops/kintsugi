using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>
/// The Clients screen's half of the Windows repair media: what is on offer, and asking for a new ISO. Asking is the
/// approval, so it is an administrator's action with their name on it, and the server signs what they gave it then
/// (see <see cref="IWindowsRepairMedia"/>).
/// </summary>
[ApiController]
[Route("api/admin/windows-media")]
[Produces("application/json")]
[RequireAdminSession]
public class AdminWindowsRepairMediaController : ControllerBase
{
    private readonly IWindowsRepairMedia _media;

    public AdminWindowsRepairMediaController(IWindowsRepairMedia media)
    {
        _media = media;
    }

    [HttpGet]
    [ProducesResponseType(typeof(WindowsRepairMediaStatus), StatusCodes.Status200OK)]
    public async Task<ActionResult<WindowsRepairMediaStatus>> Get(CancellationToken cancellationToken) =>
        Ok(await _media.GetStatusAsync(cancellationToken));

    /// <summary>Queues a download of Microsoft's ISO. 400 for a link, hash, build or language the rules refuse; 409 while
    /// another download is queued or running.</summary>
    [HttpPost]
    [ProducesResponseType(typeof(WindowsRepairMediaJob), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RequestMedium([FromBody] RequestWindowsRepairMediaRequest body, CancellationToken cancellationToken)
    {
        try
        {
            var job = await _media.RequestAsync(
                body.DownloadUrl, body.Sha256, body.Build, body.Language, AdminRemoteControlController.DescribeRequester(User), cancellationToken);
            return Accepted(job);
        }
        catch (ArgumentException ex)
        {
            return ValidationProblem(new ValidationProblemDetails(new Dictionary<string, string[]> { [ex.ParamName ?? "request"] = [ex.Message.Split(" (Parameter")[0]] }));
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new ProblemDetails { Title = ex.Message, Status = StatusCodes.Status409Conflict });
        }
    }
}

public sealed record RequestWindowsRepairMediaRequest(string DownloadUrl, string Sha256, int Build, string Language);
