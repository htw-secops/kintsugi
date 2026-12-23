using Kintsugi.Domain.Common;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// What a distribution's own security team says about one CVE in one source package on one
/// release (IP-1341). Ubuntu publishes <c>deferred</c>, <c>ignored</c> and <c>not-affected</c> as
/// well as <c>released</c>, and OSV carries only the advisories for fixes that shipped, so this is
/// the only place "Ubuntu has no fix, and may never have one" is recorded.
/// </summary>
/// <remarks>
/// Replaced as a set per CVE and distribution each time it is fetched, so a status that Ubuntu
/// changed (needed → released) cannot linger beside the new one. Public data only: no host, person
/// or address is ever stored here.
/// </remarks>
public class DistroCveStatus : BaseEntity
{
    public const string Ubuntu = "ubuntu";

    public string CveId { get; private set; } = default!;
    public string Distro { get; private set; } = default!;

    /// <summary>The release codename — <c>jammy</c>, <c>noble</c> — never the version number.</summary>
    public string Release { get; private set; } = default!;

    public string SourcePackage { get; private set; } = default!;

    /// <summary><c>released</c>, <c>needed</c>, <c>deferred</c>, <c>ignored</c>, <c>not-affected</c>,
    /// <c>needs-triage</c>, <c>pending</c> or <c>DNE</c>, as the distribution spells it.</summary>
    public string Status { get; private set; } = default!;

    /// <summary>The fixed package version, only when <see cref="Status"/> is <c>released</c>.</summary>
    public string? FixedVersion { get; private set; }

    /// <summary>The archive pocket Ubuntu lists the status under: <c>security</c>, <c>updates</c>, <c>esm-infra</c>,
    /// <c>esm-apps</c>. Null on a row stored before the column existed.</summary>
    public string? Pocket { get; private set; }

    /// <summary>An ESM pocket (<c>esm-infra</c>, <c>esm-apps</c>…): a fix there reaches only devices attached to
    /// Ubuntu Pro, so it is not the normal fix a patch run delivers.</summary>
    public bool IsEsm => IsEsmPocket(Pocket);

    public static bool IsEsmPocket(string? pocket) => pocket?.StartsWith("esm", StringComparison.OrdinalIgnoreCase) == true;

    public DateTimeOffset FetchedAtUtc { get; private set; }

    private DistroCveStatus() { }

    public static DistroCveStatus Create(
        string cveId, string distro, string release, string sourcePackage, string status, string? fixedVersion,
        DateTimeOffset fetchedAtUtc, string? pocket = null) =>
        new()
        {
            CveId = cveId.ToUpperInvariant(),
            Distro = distro,
            Release = release,
            SourcePackage = sourcePackage,
            Status = status,
            FixedVersion = string.Equals(status, "released", StringComparison.Ordinal) ? fixedVersion : null,
            Pocket = pocket,
            FetchedAtUtc = fetchedAtUtc
        };
}
