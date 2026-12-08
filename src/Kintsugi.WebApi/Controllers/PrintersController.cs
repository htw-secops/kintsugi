using MediatR;
using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.Printers;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>
/// The Windows agent's two printer routes (<c>printers.rs</c>): fetch the signed printers this PC gets, and report what it
/// did with each. The browser's end is <see cref="AdminPrintersController"/>.
/// </summary>
/// <remarks>
/// <strong>Both paths are in nginx's exact-match agent regex in <c>nginx/default.conf</c></strong>, each its own single
/// segment because that regex matches one, and <c>[RequireAgentIdentity]</c> ties each request to the host its certificate
/// belongs to. <c>PrinterAgentRouteTests</c> fails if either drops out of the regex or loses the attribute.
/// </remarks>
[ApiController]
[Produces("application/json")]
public class PrintersController : ControllerBase
{
    private readonly ISender _sender;

    public PrintersController(ISender sender)
    {
        _sender = sender;
    }

    [HttpGet("/api/printers")]
    [RequireAgentIdentity]
    [ProducesResponseType(typeof(AgentPrintersDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<AgentPrintersDto>> Get([FromQuery] string serialNumber, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetAgentPrintersQuery(serialNumber), cancellationToken));

    [HttpPost("/api/printer-results")]
    [RequireAgentIdentity]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Report(ReportPrinterResultsCommand command, CancellationToken cancellationToken)
    {
        await _sender.Send(command, cancellationToken);
        return NoContent();
    }
}

/// <summary>
/// A printer driver package's bytes, for the Windows agent to install a printer. The maker BIOS route's twin: a package is
/// the same for every PC, so there is no serial number to bind the caller to, and nginx requires a fleet certificate on its
/// own location (<c>/api/agent-packages/printer-drivers</c>), which <see cref="RequireAgentCertificateAttribute"/> checks
/// again here. The agent checks the bytes against the SHA-256 in the printer's signed text.
/// </summary>
[ApiController]
[Route("api/agent-packages/printer-drivers")]
[RequireAgentCertificate]
public class PrinterDriverPackagesController : ControllerBase
{
    private readonly ISender _sender;

    public PrinterDriverPackagesController(ISender sender)
    {
        _sender = sender;
    }

    [HttpGet("{sha256}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(string sha256, CancellationToken cancellationToken) =>
        await _sender.Send(new GetPrinterDriverPackageFileQuery(sha256), cancellationToken) is { } stream
            ? File(stream, "application/zip", $"{sha256.ToLowerInvariant()}.zip")
            : NotFound();
}
