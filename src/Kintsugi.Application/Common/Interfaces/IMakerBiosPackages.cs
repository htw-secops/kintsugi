namespace Kintsugi.Application.Common.Interfaces;

/// <summary>
/// Kintsugi's copies of the makers' BIOS packages, one per board, for the repair ladder's maker BIOS step: the maker's
/// newest BIOS when Windows Update does not offer it yet. HP only. Each is downloaded from the maker's own host, checked
/// against the SHA-256 in the maker's catalog, and signed by this server with no person in between (Shane, 2 Dec 2026):
/// what makes it trustworthy is the maker's catalog hash and, on the device, the maker's code signature. See "Maker BIOS
/// updates" in <c>src/CLAUDE.md</c> and <c>clients/windows-agent/src/maker_bios.rs</c>.
/// </summary>
public interface IMakerBiosPackages
{
    /// <summary>
    /// Whether this device can be given the maker's BIOS now: an HP whose BIOS is behind the newest, a package for that
    /// release at least <c>MakerBiosRules.Soak</c> old, downloaded, checked and signed. Downloads it if it is not here yet.
    /// Never throws for a catalog or download that went wrong; the reason says what stopped it.
    /// </summary>
    Task<MakerBiosReadiness> PrepareAsync(string? manufacturer, string? board, string? installedBios, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>What agents are offered: every package still the maker's newest for its board, so one the maker withdraws
    /// stops being offered within a day (the catalog's cache).</summary>
    Task<IReadOnlyList<MakerBiosPackage>> GetOfferedAsync(CancellationToken cancellationToken);

    /// <summary>One package's file, or null for a name nothing on offer has.</summary>
    Task<Stream?> OpenFileAsync(string fileName, CancellationToken cancellationToken);
}

/// <param name="Signature">This server's signature over <c>MakerBiosRules.CanonicalText</c> of maker, board, version and
/// hash, which the agent verifies against the key it pinned at enrolment before it downloads anything.</param>
/// <param name="Source">The maker's own address it was downloaded from, and the maker's name for it.</param>
public sealed record MakerBiosPackage(
    string FileName, string Maker, string Board, string Version, string Sha256, long SizeBytes, string Signature,
    string Source, DateTimeOffset MirroredUtc);

/// <param name="Package">Null when the device is not to be given one.</param>
/// <param name="Reason">Why not, or what it is, in words for the log.</param>
public sealed record MakerBiosReadiness(MakerBiosPackage? Package, string Reason);
