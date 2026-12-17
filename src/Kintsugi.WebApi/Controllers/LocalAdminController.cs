using MediatR;
using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.Laps;
using Kintsugi.Domain.Enums;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>A reveal's body. The name of who asked comes from the session, and there is nowhere in the body to put one.</summary>
public record RevealLocalAdminPasswordRequest(string? Reason);

/// <summary>The settings form's body. <c>UpdatedBy</c> comes from the session.</summary>
public record UpdateLapsSettingsRequest(
    LapsMode Mode,
    IReadOnlyList<Guid>? PilotHostIds,
    string? AccountName,
    IReadOnlyList<string>? RetireAccounts,
    bool AllowRetire,
    int RotateAfterDays,
    int RotateAfterRevealHours,
    string? KmsKeyVersion);

/// <summary>
/// Local administrator password rotation and escrow (IP-1272). See "Local administrator passwords" in src/CLAUDE.md.
/// </summary>
/// <remarks>
/// Two kinds of route, each with its own gate. <c>POST /api/local-admin</c> and <c>POST /api/local-admin-escrow</c> are the
/// agents': <b>both are in nginx's exact-match agent regex in <c>nginx/default.conf</c></b>, without which they would take no
/// client certificate at all, and <c>[RequireAgentIdentity]</c> ties each body to the host the certificate belongs to.
/// Everything under <c>/api/admin/local-admin</c> is the admin UI's, behind <c>[RequireAdminSession]</c>. The password is in
/// exactly one response: the reveal's.
/// </remarks>
[ApiController]
[Produces("application/json")]
public class LocalAdminController : ControllerBase
{
    private readonly ISender _sender;
    private readonly ILogger<LocalAdminController> _logger;

    public LocalAdminController(ISender sender, ILogger<LocalAdminController> logger)
    {
        _sender = sender;
        _logger = logger;
    }

    /// <summary>The agent's report after a check-in; answers whether to rotate, with the signed policy.</summary>
    [HttpPost("/api/local-admin")]
    [RequireAgentIdentity]
    [ProducesResponseType(typeof(LocalAdminAnswer), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<LocalAdminAnswer>> Report(ReportLocalAdminCommand command, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(command, cancellationToken));

    /// <summary>One encrypted password, stored Pending before the agent sets it on the device.</summary>
    [HttpPost("/api/local-admin-escrow")]
    [RequireAgentIdentity]
    [ProducesResponseType(typeof(LocalAdminEscrowAnswer), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<LocalAdminEscrowAnswer>> Escrow(EscrowLocalAdminPasswordCommand command, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(command, cancellationToken));

    /// <summary>The fleet list. Never a password, and no generations.</summary>
    [HttpGet("/api/admin/local-admin")]
    [RequireAdminSession]
    [ProducesResponseType(typeof(IReadOnlyList<HostLocalAdminDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<HostLocalAdminDto>>> Fleet(CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetLocalAdminFleetQuery(), cancellationToken));

    /// <summary>One host's card: null (204) until the host has reported. Never a password.</summary>
    [HttpGet("/api/admin/local-admin/host/{hostId:guid}")]
    [RequireAdminSession]
    [ProducesResponseType(typeof(HostLocalAdminDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<HostLocalAdminDto>> ForHost(Guid hostId, CancellationToken cancellationToken)
    {
        var card = await _sender.Send(new GetHostLocalAdminQuery(hostId), cancellationToken);
        return card is null ? NoContent() : Ok(card);
    }

    [HttpGet("/api/admin/local-admin/settings")]
    [RequireAdminSession]
    [ProducesResponseType(typeof(LapsSettingsDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<LapsSettingsDto>> GetSettings(CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetLapsSettingsQuery(), cancellationToken));

    [HttpPut("/api/admin/local-admin/settings")]
    [RequireAdminSession]
    [ProducesResponseType(typeof(LapsSettingsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<LapsSettingsDto>> PutSettings(UpdateLapsSettingsRequest request, CancellationToken cancellationToken)
    {
        var actor = AdminRemoteControlController.DescribeRequester(User);
        var saved = await _sender.Send(
            new UpdateLapsSettingsCommand(
                request.Mode, request.PilotHostIds ?? [], request.AccountName ?? string.Empty, request.RetireAccounts ?? [],
                request.AllowRetire, request.RotateAfterDays, request.RotateAfterRevealHours, request.KmsKeyVersion ?? string.Empty, actor),
            cancellationToken);

        // After the save, so a refused change is not logged as made. The administrator is on the settings row, not in this line.
        _logger.LogWarning("Local admin rotation settings saved: mode {Mode}, allowRetire {AllowRetire}", saved.Mode, saved.AllowRetire);
        return Ok(saved);
    }

    /// <summary>Rotate now: the agent rotates at its next check-in.</summary>
    [HttpPost("/api/admin/local-admin/{hostId:guid}/rotate")]
    [RequireAdminSession]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Rotate(Guid hostId, CancellationToken cancellationToken)
    {
        await _sender.Send(new RequestLocalAdminRotationCommand(hostId, AdminRemoteControlController.DescribeRequester(User)), cancellationToken);
        return NoContent();
    }

    /// <summary>The lookup by serial number or hostname, removed hosts included, at most 50. Never a password.</summary>
    [HttpGet("/api/admin/local-admin/passwords")]
    [RequireAdminSession]
    [ProducesResponseType(typeof(IReadOnlyList<LocalAdminPasswordDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<IReadOnlyList<LocalAdminPasswordDto>>> Find([FromQuery] string? search, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new FindLocalAdminPasswordsQuery(search ?? string.Empty), cancellationToken));

    /// <summary>
    /// One escrowed password, once, recorded with the administrator's name and their reason. By escrow row, so a removed host's
    /// password is revealed the same way as a linked one's. A POST although it returns data, for the BitLocker reveal's reason:
    /// it writes records, and a GET could be fired by a cross-site navigation.
    /// </summary>
    [HttpPost("/api/admin/local-admin/passwords/{passwordId:guid}/reveal")]
    [RequireAdminSession]
    [ProducesResponseType(typeof(RevealedLocalAdminPasswordDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RevealedLocalAdminPasswordDto>> Reveal(Guid passwordId, RevealLocalAdminPasswordRequest request, CancellationToken cancellationToken)
    {
        var actor = AdminRemoteControlController.DescribeRequester(User);
        var revealed = await _sender.Send(new RevealLocalAdminPasswordCommand(passwordId, request.Reason ?? string.Empty, actor), cancellationToken);

        // Neither the browser nor anything between may keep a copy.
        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";

        // To the server's own log too, for whoever reads that stream, as BitLockerKeysController does. Never the password, and not
        // the reason, which is free text. The administrator is named: this line is the audit trail until a shipper exists, and
        // local_admin_password_reveals (which nothing deletes from) holds who, why and when, found by this id.
        _logger.LogWarning(
            "A local administrator password was revealed by {Actor}: serial {SerialNumber}, generation {GenerationId}, escrow row {PasswordId}; chat announced: {Announced}",
            actor, revealed.SerialNumber, revealed.GenerationId, passwordId, revealed.Announced);
        return Ok(revealed);
    }
}
