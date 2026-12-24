using MediatR;
using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.Autonomy;
using Kintsugi.Application.Autonomy.Commands.RequestAutonomyPatchNow;
using Kintsugi.Application.Autonomy.Queries.GetAutonomy;
using Kintsugi.Application.Autonomy.Queries.GetAutonomyCauseDevices;
using Kintsugi.Application.Autonomy.Queries.GetEndOfLifeReport;
using Kintsugi.Application.Autonomy.Queries.GetExposureReport;
using Kintsugi.Application.Autonomy.Queries.GetKevBacklog;
using Kintsugi.Application.Autonomy.Queries.GetMostExposedDevices;
using Kintsugi.Application.Autonomy.Queries.GetSystemUpdateStatus;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Application.Autonomy.Queries.GetWindowsUpdateStatus;
using Kintsugi.Application.Coverage;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>
/// The Autonomy page: who started each patch, what is holding patching up and how much it costs, the
/// key figures against their bands, and Patch now for a whole cause. Built only from what the server
/// records, so it covers macOS, Linux and Windows hosts alike.
/// </summary>
/// <remarks>
/// Under <c>api/admin</c> (outside nginx's agent regex) and behind <c>[RequireAdminSession]</c>: it names
/// the administrators who pressed Patch now, and Patch now acts on managed machines.
/// </remarks>
[ApiController]
[Route("api/admin/autonomy")]
[Produces("application/json")]
[RequireAdminSession]
public class AdminAutonomyController : ControllerBase
{
    private readonly ISender _sender;

    public AdminAutonomyController(ISender sender)
    {
        _sender = sender;
    }

    /// <param name="period">"7d", "30d" or "month".</param>
    /// <param name="month">"yyyy-MM", with <c>month</c>.</param>
    [HttpGet]
    [ProducesResponseType(typeof(AutonomyDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<AutonomyDto>> Get(
        [FromQuery] string period = "30d",
        [FromQuery] string? month = null,
        CancellationToken cancellationToken = default) =>
        Ok(await _sender.Send(new GetAutonomyQuery(period, month), cancellationToken));

    /// <summary>The Coverage panel (IP-1320): in CrowdStrike but not Kintsugi and the reverse, and three Snipe-IT gaps, each with its list.
    /// A request of its own so a slow read never holds up the patching figures. Counts servers in the CrowdStrike two.</summary>
    [HttpGet("coverage")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(CoverageDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<CoverageDto>> Coverage(CancellationToken cancellationToken = default) =>
        Ok(await _sender.Send(new GetCoverageQuery(), cancellationToken));

    /// <summary>Devices with an exploited (KEV) CVE open, per day, and how many are overdue (over 48 hours since first detection). The
    /// series starts the day it was first recorded; nothing before it is invented.</summary>
    /// <param name="days">7 to 365; 60 when outside that.</param>
    // Separate admin paths so an open, older tab cannot read a missing point as zero
    // or label a 48-hour count with its former 14-day policy during a rolling deploy.
    [HttpGet("v2/kev-backlog")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(KevBacklogDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<KevBacklogDto>> KevBacklog([FromQuery] int days = 60, CancellationToken cancellationToken = default) =>
        Ok(await _sender.Send(new GetKevBacklogQuery(days), cancellationToken));

    /// <summary>The devices with the most exploited (KEV) CVEs open, worst first, for the Autonomy page's "Most exposed" card.</summary>
    /// <param name="take">1 to 500; 5 when outside that.</param>
    [HttpGet("v2/most-exposed-devices")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(MostExposedDevicesDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<MostExposedDevicesDto>> MostExposedDevices([FromQuery] int take = 5, CancellationToken cancellationToken = default)
    {
        var devices = await _sender.Send(new GetMostExposedDevicesQuery(take), cancellationToken);
        return devices == null
            ? Problem(statusCode: StatusCodes.Status503ServiceUnavailable, detail: "Waiting for a current Kintsugi KEV assessment.")
            : Ok(devices);
    }

    /// <summary>Which devices run an operating system its vendor no longer fixes, or soon will stop fixing, from endoflife.date. A device it
    /// cannot match is Unknown, never supported.</summary>
    [HttpGet("end-of-life-report")]
    [ProducesResponseType(typeof(EndOfLifeReportDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<EndOfLifeReportDto>> EndOfLifeReport(CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetEndOfLifeReportQuery(), cancellationToken));

    /// <summary>The same report as CSV, one row per operating system release, for an auditor or a customer.</summary>
    [HttpGet("end-of-life-report.csv")]
    [Produces("text/csv")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    public async Task<IActionResult> EndOfLifeReportCsv(CancellationToken cancellationToken)
    {
        var report = await _sender.Send(new GetEndOfLifeReportQuery(), cancellationToken);
        return File(System.Text.Encoding.UTF8.GetBytes(Kintsugi.Application.Autonomy.EndOfLifeReport.ToCsv(report)), "text/csv", $"operating-system-support-{DateTime.UtcNow:yyyy-MM-dd}.csv");
    }

    /// <summary>Where the Windows PCs stand against the newest monthly update: the online ones by state (current, due soon,
    /// behind, restart pending, old build, cannot tell), how many offline ones are behind, and the PCs that are not current.
    /// The same verdict as the Hosts list. Servers are left out.</summary>
    [HttpGet("windows-updates")]
    [ProducesResponseType(typeof(WindowsUpdateStatusDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<WindowsUpdateStatusDto>> WindowsUpdates(CancellationToken cancellationToken = default) =>
        Ok(await _sender.Send(new GetWindowsUpdateStatusQuery(), cancellationToken));

    /// <summary>The same card for the Macs (<c>system=macos</c>) or the Linux machines (<c>system=linux</c>): online devices by state
    /// (current, due soon, behind, restart pending, update failed, cannot tell), how many offline ones are behind, and the devices
    /// that are not current. "Behind" is an update waiting for 24 hours or more. Servers are left out.</summary>
    [HttpGet("system-updates")]
    [ProducesResponseType(typeof(SystemUpdateStatusDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<SystemUpdateStatusDto>> SystemUpdates([FromQuery] string system, CancellationToken cancellationToken = default)
    {
        var name = system?.ToLowerInvariant() switch { "macos" => PlatformBucket.MacOs, "linux" => PlatformBucket.Linux, _ => null };
        return name is null
            ? BadRequest("system must be macos or linux.")
            : Ok(await _sender.Send(new GetSystemUpdateStatusQuery(name), cancellationToken));
    }

    /// <summary>The known-exploited CVEs still open on a device: how many, how old (CISA's listing date and Kintsugi's own
    /// first-seen date), by severity, and an estimate of when devices open reaches zero. The same figures as the KEV chart.</summary>
    [HttpGet("v2/exposure-report")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(ExposureReportDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<ExposureReportDto>> GetExposureReport(CancellationToken cancellationToken = default) =>
        Ok(await _sender.Send(new GetExposureReportQuery(), cancellationToken));

    /// <summary>The same report's CVE rows as a CSV file.</summary>
    [HttpGet("v2/exposure-report.csv")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [Produces("text/csv")]
    public async Task<IActionResult> ExposureReportCsv(CancellationToken cancellationToken = default)
    {
        var report = await _sender.Send(new GetExposureReportQuery(), cancellationToken);
        return File(System.Text.Encoding.UTF8.GetBytes(Kintsugi.Application.Autonomy.ExposureReport.ToCsv(report)), "text/csv",
            $"exploited-cves-{report.AsOfUtc:yyyy-MM-dd}.csv");
    }

    /// <summary>A page of the devices held up by one cause, optionally filtered by name.</summary>
    [HttpGet("causes/{key}/devices")]
    [ProducesResponseType(typeof(AutonomyDevicesPageDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AutonomyDevicesPageDto>> Devices(
        string key,
        [FromQuery] int skip = 0,
        [FromQuery] int take = 25,
        [FromQuery] string? search = null,
        CancellationToken cancellationToken = default) =>
        Ok(await _sender.Send(new GetAutonomyCauseDevicesQuery(key, skip, take, search), cancellationToken));

    public record PatchNowRequest(int ExpectedConnected, bool IncludeOffline);

    /// <summary>Patch now for every Windows device in the cause. The administrator is the signed-in one,
    /// set here and never read from the body.</summary>
    [HttpPost("causes/{key}/patch-now")]
    [ProducesResponseType(typeof(AutonomyPatchNowResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<AutonomyPatchNowResult>> PatchNow(
        string key,
        PatchNowRequest request,
        CancellationToken cancellationToken) =>
        Ok(await _sender.Send(
            new RequestAutonomyPatchNowCommand(key, request.ExpectedConnected, request.IncludeOffline, AdminRemoteControlController.DescribeRequester(User)),
            cancellationToken));
}
