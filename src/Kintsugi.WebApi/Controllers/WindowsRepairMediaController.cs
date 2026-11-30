using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>
/// The Windows agent's read of the repair media (<c>repair_install.rs</c>): what is on offer, and the ISO itself.
/// </summary>
/// <remarks>
/// Any enrolled host may read it, so nginx requires a fleet client certificate on its own location
/// (<c>/api/agent-packages/windows-media</c>) without tying it to a serial number, and this controller checks nginx said
/// so (<see cref="RequireAgentIdentityAttribute.NginxVerifiedACertificate"/>). Not anonymous like App Installer's copy:
/// at 7 GB a download, an open route would let anyone run up the server's egress. The ISO is served with range
/// requests, so a host on a poor link resumes rather than starts again, and nginx streams it without spooling.
/// </remarks>
[ApiController]
[Route("api/agent-packages/windows-media")]
public class WindowsRepairMediaController : ControllerBase
{
    private readonly IWindowsRepairMedia _media;

    public WindowsRepairMediaController(IWindowsRepairMedia media)
    {
        _media = media;
    }

    /// <summary>Each medium on offer, with the signature the agent checks before downloading it.</summary>
    [HttpGet]
    [Produces("application/json")]
    [ProducesResponseType(typeof(AgentRepairMediaDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetOffer(CancellationToken cancellationToken)
    {
        if (!RequireAgentIdentityAttribute.NginxVerifiedACertificate(Request))
        {
            return Forbid();
        }

        var status = await _media.GetStatusAsync(cancellationToken);
        return Ok(new AgentRepairMediaDto(status.Media
            .Select(m => new AgentRepairMediumDto(m.FileName, m.Sha256, m.SizeBytes, m.Build, m.Language, m.Signature))
            .ToList()));
    }

    /// <summary>One ISO the offer lists; any other name is a 404.</summary>
    [HttpGet("files/{fileName}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status206PartialContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetFile(string fileName, CancellationToken cancellationToken)
    {
        if (!RequireAgentIdentityAttribute.NginxVerifiedACertificate(Request))
        {
            return Forbid();
        }

        return await _media.OpenFileAsync(fileName, cancellationToken) is { } stream
            ? File(stream, "application/octet-stream", fileName, enableRangeProcessing: true)
            : NotFound();
    }
}

/// <summary>Mirrored by <c>repair_install::Offer</c> in the Windows agent.</summary>
public sealed record AgentRepairMediaDto(IReadOnlyList<AgentRepairMediumDto> Media);

public sealed record AgentRepairMediumDto(string FileName, string Sha256, long SizeBytes, int Build, string Language, string Signature);
