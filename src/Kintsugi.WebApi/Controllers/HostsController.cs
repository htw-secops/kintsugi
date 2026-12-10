using MediatR;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Hosts;
using Kintsugi.Application.Hosts.Commands.ConfirmHostRemoval;
using Kintsugi.Application.Hosts.Commands.CreateHost;
using Kintsugi.Application.Hosts.Commands.EnrollAgent;
using Kintsugi.Application.Hosts.Commands.ImportHostProfiles;
using Kintsugi.Application.Hosts.Commands.RevealAssignedPerson;
using Kintsugi.Application.Hosts.Commands.SetHostMaintenance;
using Kintsugi.Application.Hosts.Commands.UpdateHostProfile;
using Kintsugi.Application.Hosts.Commands.ReportOperatingSystemPatched;
using Kintsugi.Application.Hosts.Commands.RequestHostRemoval;
using Kintsugi.Application.Hosts.Queries.GetHostById;
using Kintsugi.Application.Hosts.Queries.GetHosts;
using Kintsugi.WebApi.Filters;
using Kintsugi.WebApi.Security;

namespace Kintsugi.WebApi.Controllers;

[ApiController]
[Route("api/[controller]")]
[Produces("application/json")]
public class HostsController : ControllerBase
{
    private readonly ISender _sender;
    private readonly IAgentApiOptions _agentApiOptions;

    public HostsController(ISender sender, IAgentApiOptions agentApiOptions)
    {
        _sender = sender;
        _agentApiOptions = agentApiOptions;
    }

    /// <summary>Lists all managed hosts.</summary>
    // Admin-gated: the whole fleet inventory.
    [HttpGet]
    [RequireAdminSession]
    [ProducesResponseType(typeof(IReadOnlyList<HostDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<HostDto>>> GetAll(CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetHostsQuery(), cancellationToken));

    /// <summary>Gets a single host by id.</summary>
    // Admin-gated: one host's full detail.
    [HttpGet("{id:guid}")]
    [RequireAdminSession]
    [ProducesResponseType(typeof(HostDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<HostDto>> GetById(Guid id, CancellationToken cancellationToken)
    {
        var host = await _sender.Send(new GetHostByIdQuery(id), cancellationToken);
        return host is null ? NotFound() : Ok(host);
    }

    /// <summary>
    /// Registers a host by hostname and serial number, or refreshes its last-seen status
    /// and hostname if a host with that serial number is already registered. Safe to call
    /// repeatedly (e.g. on every boot and on a recurring schedule). The response's
    /// <c>suggestedCheckInMinute</c> is only ever set when this host's reported
    /// <c>checkInMinute</c> is carrying more load than others right now — see
    /// <see cref="Application.Common.Interfaces.ICheckInLoadBalancer"/> — and the agent is
    /// expected to switch to it (see clients/macos-agent/src/checkin_schedule.rs).
    /// </summary>
    [HttpPost("/api/host")]
    [RequireAgentIdentity]
    [ProducesResponseType(typeof(CreateHostResult), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(CreateHostResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<CreateHostResult>> Create(CreateHostCommand command, CancellationToken cancellationToken)
    {
        // The real client address: UseForwardedHeaders has already taken it from nginx's X-Forwarded-For (Program.cs).
        var from = HttpContext.Connection.RemoteIpAddress;
        command = command with { PublicIpAddress = (from is { IsIPv4MappedToIPv6: true } ? from.MapToIPv4() : from)?.ToString() };
        var result = await _sender.Send(command, cancellationToken) with { AgentApiBaseUrl = _agentApiOptions.AgentApiBaseUrl };
        return result.WasCreated
            ? CreatedAtAction(nameof(GetById), new { id = result.Host.Id }, result)
            : Ok(result);
    }

    /// <summary>
    /// A brand-new agent's one-time bootstrap: presents the shared enrollment token plus a CSR it
    /// generated locally (its private key never leaves the agent), and gets back a client
    /// certificate — signed by this fleet's own CA — bound to its serial number. nginx requires
    /// and verifies that certificate on every subsequent agent-only request (see
    /// nginx/default.conf); deliberately not behind <see cref="RequireAgentIdentityAttribute"/>
    /// itself, since an unenrolled agent has no certificate yet to be checked against. That makes
    /// it the one agent route with nothing in front of it but the token, so it is the one route
    /// that is rate-limited — see <see cref="EnrollmentRateLimit"/>.
    /// </summary>
    [HttpPost("/api/host/enroll")]
    [EnableRateLimiting(EnrollmentRateLimit.PolicyName)]
    [ProducesResponseType(typeof(EnrollAgentResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<EnrollAgentResult>> Enroll(EnrollAgentCommand command, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(command, cancellationToken));

    /// <summary>
    /// Records that an agent successfully installed a pending macOS update — called right after
    /// the root daemon's install-via-daemon handoff reports success, so this host's pending-update
    /// flag and target version clear immediately rather than waiting on its next check-in to
    /// re-derive them from a fresh <c>softwareupdate -l</c> run.
    /// </summary>
    [HttpPost("/api/os-patch-results")]
    [RequireAgentIdentity]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ReportOperatingSystemPatched(ReportOperatingSystemPatchedCommand command, CancellationToken cancellationToken)
    {
        await _sender.Send(command, cancellationToken);
        return NoContent();
    }

    /// <summary>
    /// Removes a host: hides it from the hosts list immediately, and flags it so its next
    /// check-in's response (see <see cref="Create"/> and <c>HostDto.RemovalRequested</c>) tells the
    /// agent to uninstall itself completely from the host machine. The record itself stays
    /// soft-deleted, not gone, until that agent confirms it actually did so — see
    /// <see cref="ConfirmRemoval"/>.
    /// </summary>
    // Admin-gated, and the most important one on this controller: destructive, browser-initiated,
    // and "hosts" being plural means it never matched nginx's agent regex, so it was reachable by
    // anyone who could reach the server.
    [HttpDelete("{id:guid}")]
    [RequireAdminSession]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RequestRemoval(Guid id, CancellationToken cancellationToken)
    {
        await _sender.Send(new RequestHostRemovalCommand(id), cancellationToken);
        return NoContent();
    }

    public record MaintenanceBody(DateTimeOffset? Until, string? Reason);

    /// <summary>
    /// Puts a host in maintenance mode: the server gives it no patch work and refuses Patch now for it until the
    /// optional end time, or until an administrator ends it. Asking again changes the end time and the reason.
    /// </summary>
    // Admin-gated, and under the plural "hosts" so it never matched nginx's agent regex.
    [HttpPut("{id:guid}/maintenance")]
    [RequireAdminSession]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> StartMaintenance(Guid id, [FromBody] MaintenanceBody body, CancellationToken cancellationToken)
    {
        await _sender.Send(
            new SetHostMaintenanceCommand(id, true, body.Until, body.Reason, AdminRemoteControlController.DescribeRequester(User)),
            cancellationToken);
        return NoContent();
    }

    /// <summary>Takes a host out of maintenance mode. Ending what is not on is not an error.</summary>
    [HttpDelete("{id:guid}/maintenance")]
    [RequireAdminSession]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> EndMaintenance(Guid id, CancellationToken cancellationToken)
    {
        await _sender.Send(
            new SetHostMaintenanceCommand(id, false, null, null, AdminRemoteControlController.DescribeRequester(User)),
            cancellationToken);
        return NoContent();
    }

    public record UpdateProfileBody(IReadOnlyList<Guid> HostIds, string? Organization, string? Department, string? Location, bool ClearAssignedPerson = false);

    public record UpdateProfileResult(int Updated);

    /// <summary>
    /// Sets the organization, department and/or location of several hosts, and with <c>clearAssignedPerson</c> removes
    /// the stored name and email. A field that is null (or absent) is left alone and an empty one clears it. The
    /// administrator is the signed-in one, set here and never read from the body.
    /// </summary>
    // Admin-gated, and under the plural "hosts" so it never matched nginx's agent regex.
    [HttpPut("profile")]
    [RequireAdminSession]
    [ProducesResponseType(typeof(UpdateProfileResult), StatusCodes.Status200OK)]
    public async Task<ActionResult<UpdateProfileResult>> UpdateProfile([FromBody] UpdateProfileBody body, CancellationToken cancellationToken)
    {
        var updated = await _sender.Send(
            new UpdateHostProfileCommand(
                body.HostIds ?? [], body.Organization, body.Department, body.Location,
                AdminRemoteControlController.DescribeRequester(User), body.ClearAssignedPerson),
            cancellationToken);
        return Ok(new UpdateProfileResult(updated));
    }

    public record ImportProfilesBody(IReadOnlyList<HostProfileRow> Rows);

    /// <summary>
    /// Applies an inventory export (Snipe-IT's assets list) to the hosts it names, matched by serial number. The browser has
    /// already reduced the file to the columns the administrator chose, so names and emails are only here when they were
    /// asked for.
    /// </summary>
    [HttpPost("import")]
    [RequireAdminSession]
    [ProducesResponseType(typeof(ImportHostProfilesResult), StatusCodes.Status200OK)]
    public async Task<ActionResult<ImportHostProfilesResult>> ImportProfiles([FromBody] ImportProfilesBody body, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(
            new ImportHostProfilesCommand(body.Rows ?? [], AdminRemoteControlController.DescribeRequester(User)),
            cancellationToken));

    /// <summary>
    /// The full name and email of the person this host is assigned to. Reading them is recorded on the host's timeline
    /// with the administrator's name.
    /// </summary>
    // A POST although it returns data: it writes that record, and a GET could be fired by a cross-site navigation in
    // an administrator's browser, leaving reveals under their name that they never made.
    [HttpPost("{id:guid}/assigned-person/reveal")]
    [RequireAdminSession]
    [ProducesResponseType(typeof(AssignedPersonDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AssignedPersonDto>> RevealAssignedPerson(Guid id, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new RevealAssignedPersonCommand(id, AdminRemoteControlController.DescribeRequester(User)), cancellationToken));

    /// <summary>
    /// The agent's final word after a requested removal: it has finished uninstalling itself
    /// completely from the host machine. This is what actually deletes the host record — see
    /// <see cref="RequestRemoval"/>.
    /// </summary>
    [HttpPost("/api/host-removed")]
    [RequireAgentIdentity]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ConfirmRemoval(ConfirmHostRemovalCommand command, CancellationToken cancellationToken)
    {
        await _sender.Send(command, cancellationToken);
        return NoContent();
    }
}
