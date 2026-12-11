using MediatR;
using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.BitLockerKeys;
using Kintsugi.Application.BitLockerKeys.Commands.ReportBitLockerKeys;
using Kintsugi.Application.BitLockerKeys.Commands.RevealBitLockerKey;
using Kintsugi.Application.BitLockerKeys.Queries;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>A reveal's body: why the key is needed. The name of who asked comes from the session.</summary>
public record RevealBitLockerKeyRequest(string? Reason);

/// <summary>
/// BitLocker recovery-key escrow and reveal (IP-1158). See "BitLocker recovery keys" in src/CLAUDE.md.
/// </summary>
/// <remarks>
/// Two kinds of route, each with its own gate. <c>POST /api/bitlocker-keys</c> is the Windows agent's: <b>added to nginx's
/// exact-match agent regex in <c>nginx/default.conf</c></b>, without which it would take no client certificate at all, and
/// <c>[RequireAgentIdentity]</c> ties the report to the host the certificate belongs to. Everything under
/// <c>/api/admin/bitlocker-keys</c> is the admin UI's, behind <c>[RequireAdminSession]</c> and nginx's general
/// <c>/api</c> block. IP-1159 (enforce) and IP-1160 (rotate) reuse the agent route and the storage.
/// </remarks>
[ApiController]
[Produces("application/json")]
public class BitLockerKeysController : ControllerBase
{
    private readonly ISender _sender;
    private readonly ILogger<BitLockerKeysController> _logger;

    public BitLockerKeysController(ISender sender, ILogger<BitLockerKeysController> logger)
    {
        _sender = sender;
        _logger = logger;
    }

    /// <summary>The agent's escrow exchange; answers the protector IDs it should send again with their password.</summary>
    [HttpPost("/api/bitlocker-keys")]
    [RequireAgentIdentity]
    [ProducesResponseType(typeof(BitLockerKeysAnswer), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<BitLockerKeysAnswer>> Report(ReportBitLockerKeysCommand command, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(command, cancellationToken));

    /// <summary>One host's keys, current and superseded. Never a password.</summary>
    [HttpGet("/api/admin/bitlocker-keys/host/{hostId:guid}")]
    [RequireAdminSession]
    [ProducesResponseType(typeof(IReadOnlyList<BitLockerKeyDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<BitLockerKeyDto>>> ForHost(Guid hostId, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetHostBitLockerKeysQuery(hostId), cancellationToken));

    /// <summary>The lookup by key ID, serial number or hostname, removed hosts included. Never a password.</summary>
    [HttpGet("/api/admin/bitlocker-keys")]
    [RequireAdminSession]
    [ProducesResponseType(typeof(IReadOnlyList<BitLockerKeyDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<IReadOnlyList<BitLockerKeyDto>>> Find([FromQuery] string? search, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new FindBitLockerKeysQuery(search ?? string.Empty), cancellationToken));

    /// <summary>
    /// The password, once, recorded with the administrator's name and their reason. A POST although it returns data, for
    /// <c>RevealAssignedPerson</c>'s reason: it writes that record, and a GET could be fired by a cross-site navigation.
    /// </summary>
    [HttpPost("/api/admin/bitlocker-keys/{id:guid}/reveal")]
    [RequireAdminSession]
    [ProducesResponseType(typeof(RevealedBitLockerKeyDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<RevealedBitLockerKeyDto>> Reveal(Guid id, RevealBitLockerKeyRequest request, CancellationToken cancellationToken)
    {
        var actor = AdminRemoteControlController.DescribeRequester(User);
        var revealed = await _sender.Send(new RevealBitLockerKeyCommand(id, request.Reason ?? string.Empty, actor), cancellationToken);

        // Neither the browser nor anything between may keep a copy.
        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";

        // To the server's own log too, for whoever reads that stream. Never the password; not the reason, which is free
        // text; and not the administrator, whose email is personal data the log stream need not carry. Who and why are in
        // bitlocker_key_reveals and the host's timeline, found by this key's id.
        _logger.LogWarning("BitLocker recovery key {KeyId} ({ProtectorId}) was revealed", revealed.Id, revealed.ProtectorId);
        return Ok(revealed);
    }
}
