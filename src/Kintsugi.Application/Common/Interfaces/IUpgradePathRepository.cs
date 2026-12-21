using Kintsugi.Domain.Enums;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

public interface IUpgradePathRepository
{
    Task<UpgradePath?> GetAsync(string applicationName, string platform, CancellationToken cancellationToken);

    /// <summary>Looks up the upgrade path recorded against one application identifier. First match if
    /// more than one row somehow shares an identifier; that shouldn't normally happen since a bundle
    /// identifier is specific to one application.</summary>
    Task<UpgradePath?> GetByApplicationIdentifierAsync(string applicationIdentifier, CancellationToken cancellationToken);

    Task AddAsync(UpgradePath upgradePath, CancellationToken cancellationToken);

    /// <summary>Every row recorded for this application name, across whichever platform bucket(s)
    /// it happens to be stored under — used to find and retire a row left over under the wrong
    /// bucket after a package-manager-managed application's canonical platform changed (see
    /// <c>RegisterApplicationsCommandHandler</c>'s Homebrew seeding), rather than leaving it to sit
    /// forever as an orphaned duplicate that keeps shadowing the correct one.</summary>
    Task<IReadOnlyList<UpgradePath>> GetAllForApplicationAsync(string applicationName, CancellationToken cancellationToken);

    void Remove(UpgradePath upgradePath);

    /// <summary>The signature already recorded on some other row whose <see cref="UpgradePath.Script"/>
    /// is byte-for-byte identical, if one exists — lets a package-manager row inherit a human's prior
    /// review the moment its own script content (see <c>RecognizedPackageManager.BuildScript</c>, which
    /// produces one text for every row of a manager, its own included) matches one that's already
    /// been signed, rather than needing its own separate "Sign Script" review.</summary>
    Task<string?> FindExistingSignatureForScriptAsync(string script, CancellationToken cancellationToken);

    /// <summary>The script the signed rows of one package-manager bucket hold, with its signature, or
    /// null when nothing in that bucket has been signed. What <see cref="PackageManagerBucketScript"/>
    /// gives a new or unsigned row, so a bucket never splits between the text a human reviewed and
    /// the text this build would write. Should a bucket hold more than one signed text (a human
    /// pasted and then signed a different script on one row), the one on the most rows is returned —
    /// it is what the fleet mostly runs — with the script's bytes as the tiebreaker, so the answer is
    /// stable across calls.</summary>
    Task<PackageManagerBucketScript?> GetSignedPackageManagerScriptAsync(string platform, CancellationToken cancellationToken);

    /// <summary>Every currently-unsigned row whose <see cref="UpgradePath.Script"/> is byte-for-byte
    /// identical to <paramref name="script"/> — used to propagate one freshly-signed Homebrew
    /// script's signature immediately to every other already-resolved row sharing that same content
    /// (see <c>SignUpgradePathScriptCommandHandler</c>), instead of leaving them to self-heal only
    /// the next time each one happens to get rescanned or re-registered.</summary>
    Task<IReadOnlyList<UpgradePath>> GetUnsignedRowsWithScriptAsync(string script, CancellationToken cancellationToken);

    /// <summary>Every row that carries no human-approved script signature yet — either because no
    /// script has been resolved for it at all, or because one has and nobody has reviewed it. These
    /// are what the Upgrade Scripts page offers approved content for, and the only rows adoption is
    /// ever allowed to touch (see <c>UpgradePath.AdoptApprovedScript</c>).</summary>
    Task<IReadOnlyList<UpgradePath>> GetRowsWithoutScriptSignatureAsync(CancellationToken cancellationToken);

    /// <summary>Every installed (host, application) pairing joined with its known upgrade path, if
    /// any has been researched, scoped to one host. Intended for the kintsugi-agent's own use —
    /// not for an unscoped, fleet-wide listing, which <see cref="GetSummariesAsync"/> covers instead.</summary>
    Task<IReadOnlyList<UpgradeStatusDto>> GetStatusesAsync(string serialNumber, CancellationToken cancellationToken);

    /// <summary>The single upgrade path one host's named application resolves to — the same
    /// resolution <see cref="GetStatusesAsync"/> performs per row, for one application rather than
    /// all of them.</summary>
    /// <remarks>
    /// Exists because the platform an application resolves to is a *bucket* ("Homebrew", "winget",
    /// "macOS", ...) that depends on which package manager owns that particular installation, not
    /// on the host's operating system — so it cannot be derived from anything an agent sends. See
    /// <c>ReportPatchFailureCommandHandler</c>, the only caller, and the remarks on
    /// <c>Kintsugi.Domain.Entities.PatchFailure</c>.
    /// </remarks>
    Task<UpgradePath?> ResolveForHostAsync(string serialNumber, string applicationName, CancellationToken cancellationToken);

    /// <summary>One row per (application, platform) upgrade path, with host counts aggregated at
    /// the database level — safe to call across a large fleet, unlike expanding to one row per host.</summary>
    Task<IReadOnlyList<UpgradePathSummaryDto>> GetSummariesAsync(CancellationToken cancellationToken);

    /// <summary>Each upgrade path's name, platform and status, and nothing else. For a caller that only needs to know what
    /// research found, so it does not read every row's <c>Script</c>.</summary>
    Task<IReadOnlyList<UpgradePathStatusRow>> GetPathStatusesAsync(CancellationToken cancellationToken);

    /// <summary>Every (host, application) pairing whose installed version is behind the latest known
    /// one, fleet-wide.</summary>
    /// <remarks>
    /// Unscoped, unlike <see cref="GetStatusesAsync(string, CancellationToken)"/> — deliberately, and
    /// only because the caller genuinely needs one row per (host, application): the Vanta sync sends
    /// exactly that shape, one package-vulnerability record per out-of-date installation, so there is
    /// no cheaper form of the same answer. It materializes the same installed-application rows
    /// <see cref="GetSummariesAsync"/> and <see cref="GetInstallationPatchStatusesAsync"/> already do,
    /// and returns only the out-of-date ones, so what comes back is bounded by how far behind the
    /// fleet is rather than by its size. It is not an agent-facing query and should not become one.
    /// </remarks>
    Task<IReadOnlyList<UpgradeStatusDto>> GetOutdatedStatusesAsync(CancellationToken cancellationToken);

    /// <summary>Every upgrade path currently resolved via an AI-generated script — what "Check for
    /// Updates" re-checks by running each one's own <c>--update-version</c> mode, with no AI call
    /// involved.</summary>
    Task<IReadOnlyList<UpgradePath>> GetScriptUpgradePathsAsync(CancellationToken cancellationToken);

    /// <summary>The rows of <see cref="GetScriptUpgradePathsAsync(CancellationToken)"/> whose
    /// <see cref="UpgradePath.Platform"/> is <paramref name="platform"/> — one package manager's
    /// bucket, in practice. What <c>TakeServerWrittenScriptCommandHandler</c> reads to find every
    /// row holding one script: the match is on a content hash computed here rather than a column,
    /// so the bucket has to be loaded and the rows compared in memory.</summary>
    Task<IReadOnlyList<UpgradePath>> GetScriptUpgradePathsAsync(string platform, CancellationToken cancellationToken);

    /// <summary>Whether each installed application is behind (unpatched), current (patched), or
    /// unknown, one row per (host, application) pairing. An installation with no resolved upgrade
    /// path carries <c>null</c> rather than being absent: nothing has researched it, so there is
    /// no verdict — which the Hosts screen's App Updates count reads as "not behind" (unknown is
    /// never counted as behind on a guess) and its CVE columns read as unpatched (a CVE match
    /// against an unresearched application is not proven fixed). The two callers deliberately
    /// disagree about which way an unknown verdict falls; see each one's own reasoning.</summary>
    Task<IReadOnlyList<InstallationPatchStatus>> GetInstallationPatchStatusesAsync(CancellationToken cancellationToken);
}

/// <param name="Platform">The bucket of the upgrade path this installation resolves to, null with none: what a
/// forced run names (<c>PatchKnownExploitedCommand</c>).</param>
/// <param name="Signed">Whether that path's script carries a signature, so an agent would run it.</param>
/// <param name="PerUserOnly">Installed for one person only (<c>InstallationRules.IsServedAnUpgrade</c>): still counted as
/// behind when it is, but no agent is served its upgrade, so nothing forces a run for it.</param>
public record InstallationPatchStatus(
    Guid HostId, string ApplicationName, string Version, bool? UpdateAvailable, string? Platform = null, bool Signed = false, bool PerUserOnly = false,
    string? LatestVersion = null);

public record UpgradePathStatusRow(string ApplicationName, string Platform, UpgradePathStatus Status, bool Signed = false);
