using MediatR;
using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.VulnerabilitySources.Commands.SyncKevFindings;
using Kintsugi.Application.VulnerabilitySources.Commands.UpdateFalconSettings;
using Kintsugi.WebApi.Filters;
using Kintsugi.WebApi.VulnerabilitySources;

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
    /// <summary>nginx's read timeout for the sync route is 180 s (<c>nginx/default.conf</c>); this ends the run first, so a
    /// Falcon that hangs gives the page this message and not a bare 504.</summary>
    private static readonly TimeSpan SyncDeadline = TimeSpan.FromSeconds(170);

    private readonly ISender _sender;
    private readonly KevSyncGate _gate;

    public AdminFalconSettingsController(ISender sender, KevSyncGate gate)
    {
        _sender = sender;
        _gate = gate;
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
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status504GatewayTimeout)]
    public async Task<ActionResult<FalconSettingsDto>> SyncNow(CancellationToken cancellationToken)
    {
        // 409 when a sync is already running (the hourly one or another press), like Vanta's: two at once would both insert
        // the same new finding and one would fail on the unique index.
        if (!await _gate.Lock.WaitAsync(0, cancellationToken))
        {
            throw new ConflictException("A CrowdStrike sync is already running. Try again in a minute.");
        }

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(SyncDeadline);
            await _sender.Send(new SyncKevFindingsCommand(), deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return StatusCode(StatusCodes.Status504GatewayTimeout, new ProblemDetails
            {
                Status = StatusCodes.Status504GatewayTimeout,
                Title = "CrowdStrike did not answer.",
                Detail = "CrowdStrike did not answer in time, so nothing was changed. Try again later.",
            });
        }
        finally
        {
            _gate.Lock.Release();
        }

        return Ok(await _sender.Send(new GetFalconSettingsQuery(), cancellationToken));
    }
}
