using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>
/// The Windows agent's read of the makers' BIOS packages (<c>maker_bios.rs</c>): what is on offer, and the package itself.
/// </summary>
/// <remarks>
/// The same kind of route as <see cref="WindowsRepairMediaController"/>: a package is the same for every device on its board,
/// so there is no serial number to bind the caller to, and nginx requires a fleet client certificate on its own location
/// (<c>/api/agent-packages/maker-bios</c>), which <see cref="RequireAgentCertificateAttribute"/> checks again here.
/// </remarks>
[ApiController]
[Route("api/agent-packages/maker-bios")]
[RequireAgentCertificate]
public class MakerBiosController : ControllerBase
{
    private readonly IMakerBiosPackages _packages;

    public MakerBiosController(IMakerBiosPackages packages)
    {
        _packages = packages;
    }

    /// <summary>Each package still the maker's newest for its board, with the signature the agent checks before downloading it.</summary>
    [HttpGet]
    [Produces("application/json")]
    [ProducesResponseType(typeof(AgentMakerBiosDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetOffer(CancellationToken cancellationToken) =>
        Ok(new AgentMakerBiosDto((await _packages.GetOfferedAsync(cancellationToken))
            .Select(p => new AgentMakerBiosPackageDto(p.FileName, p.Maker, p.Board, p.Version, p.Sha256, p.SizeBytes, p.Signature))
            .ToList()));

    /// <summary>One package the offer lists; any other name is a 404.</summary>
    [HttpGet("files/{fileName}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetFile(string fileName, CancellationToken cancellationToken) =>
        await _packages.OpenFileAsync(fileName, cancellationToken) is { } stream
            ? File(stream, "application/octet-stream", fileName)
            : NotFound();
}

/// <summary>Mirrored by <c>maker_bios::Offer</c> in the Windows agent.</summary>
public sealed record AgentMakerBiosDto(IReadOnlyList<AgentMakerBiosPackageDto> Packages);

public sealed record AgentMakerBiosPackageDto(string FileName, string Maker, string Board, string Version, string Sha256, long SizeBytes, string Signature);
