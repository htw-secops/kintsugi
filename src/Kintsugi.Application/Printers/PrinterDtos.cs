using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Printers;

// The admin UI's shapes, mirrored by hand in web/lib/data/models/ (see .claude/rules/hand-mirrored-dtos.md).

/// <summary>The Printers screen: every printer with how far it has got, the driver library, and HTW's own internet
/// addresses (<see cref="Kintsugi.Domain.Entities.PrinterSettings"/>), empty until someone saves them.</summary>
public sealed record PrintersScreenDto(
    IReadOnlyList<PrinterDto> Printers, IReadOnlyList<PrinterDriverPackageDto> DriverPackages, IReadOnlyList<string> OfficePublicAddresses);

/// <param name="AppliesTo">Windows PCs the printer is served to now.</param>
/// <param name="Installed">Of those, how many last reported it installed. The rest have failed or not reported yet.</param>
/// <param name="PrintDefaults">The captured print ticket (<c>Printer.PrintDefaults</c>), or null.</param>
public sealed record PrinterDto(
    Guid Id,
    string Name,
    string Address,
    Guid DriverPackageId,
    string DriverPackageFileName,
    string DriverName,
    bool Color,
    PrinterDuplex Duplex,
    string Paper,
    PrinterSecurePrint SecurePrint,
    IReadOnlyList<string> Replaces,
    string? Office,
    IReadOnlyList<string> Networks,
    bool NetworksActive,
    IReadOnlyList<string> AssignedHostNames,
    int AppliesTo,
    int Installed,
    int Failed,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? UpdatedAtUtc,
    string? UpdatedBy,
    string? PrintDefaults);

/// <param name="UsedBy">How many printers use it; a package in use cannot be deleted.</param>
public sealed record PrinterDriverPackageDto(
    Guid Id, string FileName, string Sha256, long SizeBytes, string? UploadedBy, DateTimeOffset UploadedUtc, int UsedBy);

/// <summary>One PC a printer is served to, with what that PC last said. <paramref name="State"/> null: not reported yet.</summary>
public sealed record PrinterHostDto(
    Guid HostId, string Hostname, string? IpAddress, PrinterMatch Match, PrinterInstallState? State, string? Detail, DateTimeOffset? ReportedUtc);

/// <summary>One printer on the host page's Printers panel.</summary>
public sealed record HostPrinterDto(
    Guid PrinterId, string Name, string? Office, PrinterMatch Match, bool IsDefault, PrinterInstallState? State, string? Detail, DateTimeOffset? ReportedUtc);

/// <summary>What the NinjaOne import did, or would do on a dry run: one row per printer in the file.</summary>
public sealed record PrinterImportDto(bool DryRun, IReadOnlyList<PrinterImportRowDto> Rows);

/// <param name="Skipped">Why the row was not imported; null when it was (or would be).</param>
public sealed record PrinterImportRowDto(string Name, string? Office, string? Network, string? DriverPackage, string? Skipped);

// The Windows agent's shapes, mirrored by hand in clients/windows-agent/src/printers.rs.

/// <param name="DefaultPrinter">The queue to make every signed-in person's default at their next sign-in, or null to leave
/// it alone. Always one of <paramref name="Printers"/>.</param>
public sealed record AgentPrintersDto(IReadOnlyList<AgentPrinterDto> Printers, string? DefaultPrinter);

/// <param name="Signature">The server's signature over <c>Printer.CanonicalTextFor</c> of the fields beside it, which the
/// agent checks with its pinned key before acting on any of them.</param>
/// <param name="PrintDefaults">A captured print ticket the agent applies to the queue, or null.</param>
/// <param name="PrintDefaultsSignature">The server's signature over <c>Printer.PrintDefaultsCanonicalTextFor</c>, which the
/// agent checks before it applies <paramref name="PrintDefaults"/>. Separate from <paramref name="Signature"/>, so an agent
/// that predates print defaults ignores both and still verifies the printer.</param>
public sealed record AgentPrinterDto(
    Guid Id,
    string Name,
    string Address,
    string DriverName,
    string DriverSha256,
    long DriverSizeBytes,
    bool Color,
    PrinterDuplex Duplex,
    string Paper,
    PrinterSecurePrint SecurePrint,
    IReadOnlyList<string> Replaces,
    string Signature,
    string? PrintDefaults,
    string? PrintDefaultsSignature);
