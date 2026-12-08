using MediatR;
using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.VulnerabilitySources.Commands.SyncKevFindings;
using Kintsugi.Application.VulnerabilitySources.Commands.UpdateFalconSettings;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>
/// The CrowdStrike Falcon API client for known-exploited findings, and how the last sync went. The secret is write-only.
/// </summary>
/// <remarks>Under <c>/api/admin/</c>, so nginx's agent-certificate regex can never match it.</remarks>
[ApiController]
[Route("api/admin/falcon-settings")]
[Produces("application/json")]
[RequireAdminSession]
public class AdminFalconSettingsController : ControllerBase
{
    private readonly ISender _sender;

    public AdminFalconSettingsController(ISender sender)
    {
        _sender = sender;
    }

    [HttpGet]
    [ProducesResponseType(typeof(FalconSettingsDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<FalconSettingsDto>> Get(CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetFalconSettingsQuery(), cancellationToken));

    [HttpPut]
    [ProducesResponseType(typeof(FalconSettingsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<FalconSettingsDto>> Update(UpdateFalconSettingsCommand command, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(command, cancellationToken));

    /// <summary>Runs the sync now instead of waiting for the hourly one, and answers with the settings so the page shows how it went.</summary>
    [HttpPost("sync")]
    [ProducesResponseType(typeof(FalconSettingsDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<FalconSettingsDto>> SyncNow(CancellationToken cancellationToken)
    {
        await _sender.Send(new SyncKevFindingsCommand(), cancellationToken);
        return Ok(await _sender.Send(new GetFalconSettingsQuery(), cancellationToken));
    }
}
