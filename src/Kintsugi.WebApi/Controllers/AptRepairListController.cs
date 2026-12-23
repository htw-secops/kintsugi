using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>The signed apt repair list a Linux agent uses to fix a known-bad apt source or refresh a vendor key (IP-1340).</summary>
/// <param name="Content">The list's JSON text exactly as signed. The agent verifies <paramref name="Signature"/> over these bytes, then parses them.</param>
/// <param name="Signature">Base64 ECDSA signature over <paramref name="Content"/> by the artifact-signing key, the key every agent pinned at enrolment.</param>
public record AptRepairListDto(string Content, string Signature);

/// <summary>
/// <c>GET /api/apt-repair-list</c>: the list of apt sources known to be wrong and the vendor keys an agent may refresh, each key
/// with the fingerprint(s) pinned in the file.
/// </summary>
/// <remarks>
/// <strong>The list is a file in the repository</strong> (<c>AptRepair/apt-repair-list.json</c>), so a change to it is a pull
/// request; there is no screen to edit it, because what it names is what an agent will rewrite under <c>/etc/apt</c> and trust
/// as a package signer. It is signed on request with the artifact-signing key, so a copy tampered with anywhere between here and
/// a device fails the agent's check. <c>[RequireAgentIdentity]</c> and the route's place in nginx's agent regex are as for the
/// Wi-Fi routes; <c>AptRepairListTests</c> checks both.
/// </remarks>
[ApiController]
[Produces("application/json")]
public class AptRepairListController : ControllerBase
{
    private const string FileName = "apt-repair-list.json";

    private readonly IArtifactSigningService _signer;

    public AptRepairListController(IArtifactSigningService signer) => _signer = signer;

    [HttpGet("/api/apt-repair-list")]
    [RequireAgentIdentity]
    [ProducesResponseType(typeof(AptRepairListDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<AptRepairListDto>> Get([FromQuery] string serialNumber, CancellationToken cancellationToken)
    {
        var content = await System.IO.File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "AptRepair", FileName), cancellationToken);
        return Ok(new AptRepairListDto(content, _signer.Sign(content)!));
    }
}
