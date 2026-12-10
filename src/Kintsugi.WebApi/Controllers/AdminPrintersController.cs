using MediatR;
using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.Authentication;
using Kintsugi.Application.Printers;
using Kintsugi.Domain.Enums;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>
/// The Printers screen: the printers Kintsugi puts on Windows PCs, who gets each, how far each has got, the driver library,
/// and the one-off import of the NinjaOne printer script's configuration. Every change answers with the whole screen,
/// <see cref="PrintersScreenDto"/>. The agent's end is <see cref="PrintersController"/>.
/// </summary>
/// <remarks>
/// <c>[RequireAdminSession]</c> on the class and under <c>/api/admin/</c>, like every browser-driven controller, so nginx's
/// general <c>/api</c> location covers it. Saving or importing a printer is what signs it, which is why only a signed-in
/// administrator can; who saved or uploaded is taken from the session, never the body.
/// </remarks>
[ApiController]
[Route("api/admin")]
[Produces("application/json")]
[RequireAdminSession]
public class AdminPrintersController : ControllerBase
{
    private readonly ISender _sender;

    public AdminPrintersController(ISender sender)
    {
        _sender = sender;
    }

    [HttpGet("printers")]
    [ProducesResponseType(typeof(PrintersScreenDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<PrintersScreenDto>> Get(CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetPrintersQuery(), cancellationToken));

    [HttpPost("printers")]
    [ProducesResponseType(typeof(PrintersScreenDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PrintersScreenDto>> Create(SavePrinterRequest request, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(request.ToCommand(null, AdminIdentity.SignerOf(User)), cancellationToken));

    [HttpPut("printers/{id:guid}")]
    [ProducesResponseType(typeof(PrintersScreenDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PrintersScreenDto>> Update(Guid id, SavePrinterRequest request, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(request.ToCommand(id, AdminIdentity.SignerOf(User)), cancellationToken));

    [HttpDelete("printers/{id:guid}")]
    [ProducesResponseType(typeof(PrintersScreenDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PrintersScreenDto>> Delete(Guid id, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new DeletePrinterCommand(id), cancellationToken));

    /// <summary>Replaces HTW's own internet addresses, which a PC must be checking in from before a printer's network can
    /// match it. An empty list turns that check off.</summary>
    [HttpPut("printers/office-addresses")]
    [ProducesResponseType(typeof(PrintersScreenDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<PrintersScreenDto>> SaveOfficeAddresses(SaveOfficeAddressesRequest request, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new SaveOfficePublicAddressesCommand(request.Addresses ?? []), cancellationToken));

    /// <summary>The PCs one printer is served to, with what each last reported.</summary>
    [HttpGet("printers/{id:guid}/hosts")]
    [ProducesResponseType(typeof(IReadOnlyList<PrinterHostDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<PrinterHostDto>>> Hosts(Guid id, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetPrinterHostsQuery(id), cancellationToken));

    /// <summary>The printers one PC gets: the host page's Printers panel.</summary>
    [HttpGet("printers/hosts/{hostId:guid}")]
    [ProducesResponseType(typeof(IReadOnlyList<HostPrinterDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<HostPrinterDto>>> ForHost(Guid hostId, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetHostPrintersQuery(hostId), cancellationToken));

    /// <summary>Imports the NinjaOne printer script's <c>printer-config.json</c>, with networks off. <c>dryRun</c> says what
    /// would happen and saves nothing.</summary>
    [HttpPost("printers/import")]
    [ProducesResponseType(typeof(PrinterImportDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<PrinterImportDto>> Import(ImportPrintersRequest request, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(
            new ImportPrintersCommand(request.Json ?? "", request.HostNames ?? [], request.DryRun, AdminIdentity.SignerOf(User)), cancellationToken));

    /// <summary>Adds a driver package: a zip of the driver's folder, up to nginx's 200 MB request ceiling.</summary>
    [HttpPost("printer-drivers")]
    [RequestSizeLimit(PrinterDriverPackageLimit)]
    [RequestFormLimits(MultipartBodyLengthLimit = PrinterDriverPackageLimit)]
    [ProducesResponseType(typeof(PrintersScreenDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PrintersScreenDto>> AddDriverPackage(IFormFile file, CancellationToken cancellationToken)
    {
        // IFormFile's stream is seekable (the body is buffered), which the handler needs to hash before storing.
        await using var stream = file.OpenReadStream();
        return Ok(await _sender.Send(new AddPrinterDriverPackageCommand(file.FileName, stream, AdminIdentity.SignerOf(User)), cancellationToken));
    }

    [HttpDelete("printer-drivers/{id:guid}")]
    [ProducesResponseType(typeof(PrintersScreenDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PrintersScreenDto>> DeleteDriverPackage(Guid id, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new DeletePrinterDriverPackageCommand(id), cancellationToken));

    /// <summary>A little over <c>PrinterDriverPackage.MaxBytes</c>, for the multipart framing around the file.</summary>
    private const long PrinterDriverPackageLimit = 201_000_000;
}

public sealed record SavePrinterRequest(
    string? Name,
    string? Address,
    Guid DriverPackageId,
    string? DriverName,
    bool Color,
    PrinterDuplex Duplex,
    string? Paper,
    PrinterSecurePrint SecurePrint,
    IReadOnlyList<string>? Replaces,
    string? Office,
    IReadOnlyList<string>? Networks,
    bool NetworksActive,
    IReadOnlyList<string>? HostNames,
    string? PrintDefaults = null)
{
    public SavePrinterCommand ToCommand(Guid? id, string? savedBy) => new(
        id, Name ?? "", Address ?? "", DriverPackageId, DriverName ?? "", Color, Duplex, Paper ?? "", SecurePrint,
        Replaces ?? [], Office, Networks ?? [], NetworksActive, HostNames ?? [], savedBy, PrintDefaults);
}

public sealed record ImportPrintersRequest(string? Json, IReadOnlyList<string>? HostNames, bool DryRun);

public sealed record SaveOfficeAddressesRequest(IReadOnlyList<string>? Addresses);
