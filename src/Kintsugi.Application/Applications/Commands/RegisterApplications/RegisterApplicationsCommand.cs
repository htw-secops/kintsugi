using MediatR;
using Kintsugi.Domain.Entities;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.Applications.Commands.RegisterApplications;

/// <summary>
/// Registers the full set of applications installed on a host, identified by
/// its serial number. Replaces any previously reported list for that host
/// (agents report a full inventory snapshot, not incremental changes).
/// </summary>
/// <param name="Packages">
/// The host's operating-system packages — dpkg, rpm or apk entries, sent by the Linux agent only.
/// Optional, so the macOS and Windows agents and any Linux agent predating the field are
/// unaffected.
/// </param>
/// <param name="PackageInventoryComplete">Only an explicit true can certify a Linux inventory.
/// False means collection failed or was truncated. Absent on older agents.</param>
/// <param name="AdditionalApplicationVersions">Reporting evidence only, including per-user versions hidden by a machine install.</param>
/// <param name="ApplicationInventoryComplete">A failed inventory must not replace applications or reconcile patch failures.</param>
/// <param name="AllUserProfilesScanned">Whether the Windows agent could inspect all local user profiles.</param>
/// <remarks>
/// <b><paramref name="Packages"/> is inventory for vulnerability assessment and nothing else.</b>
/// It lands in its own table and is invisible to the Applications screen, to
/// <c>upgrade_paths</c>, to the AI and to every patch cycle — see
/// <see cref="Kintsugi.Domain.Entities.InstalledPackage"/> for why that is a separate table
/// rather than a flag. Reporting it does not make apt or dnf a package manager this system
/// patches through; that decision is unchanged and is about something else entirely.
/// </remarks>
/// <param name="PackageDependants">The Linux agent's answer to <c>CreateHostResult.ExplainPackages</c> (IP-1341): for each
/// source package asked about, the installed packages that depend on it, at most 50 each. Package names only. Absent
/// leaves what is stored alone; present replaces this host's whole set. Display only: never matching, scoring or a script.</param>
/// <param name="RecentUserProfileInventory">Optional evidence from unloaded Windows profiles, never an installation list.</param>
/// <param name="ApplicationPublishers">Optional Windows installer evidence for exact versions and scopes.</param>
/// <param name="WindowsPackageInventory">Optional Windows package families, other signed user versions
/// and corroborated MSI codes for titles in Applications. These observations never grant an upgrade.</param>
public record RegisterApplicationsCommand(
    string SerialNumber,
    IReadOnlyList<ApplicationEntry> Applications,
    IReadOnlyList<PackageEntry>? Packages = null,
    bool? PackageInventoryComplete = null,
    IReadOnlyList<ReportedApplicationVersion>? AdditionalApplicationVersions = null,
    bool? ApplicationInventoryComplete = null,
    bool? AllUserProfilesScanned = null,
    RecentUserProfileInventory? RecentUserProfileInventory = null,
    IReadOnlyList<ApplicationPublisher>? ApplicationPublishers = null,
    WindowsPackageInventory? WindowsPackageInventory = null,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? PackageDependants = null)
    : IRequest<RegisterApplicationsResult>, IAgentScopedRequest;

public sealed record ApplicationPublisher(string Name, string Version, bool? PerUser, string Publisher);

/// <summary>
/// One reported application. When <see cref="PackageManager"/> is set, it must
/// match the <see cref="Name"/> of another entry in the same report (that
/// entry's own installation, e.g. "Homebrew") — the two are linked as
/// parent/child. Left null (or unmatched), the entry is reported standalone.
/// <see cref="ApplicationIdentifier"/> is whatever stably names this application
/// on its platform: a macOS app bundle's CFBundleIdentifier (e.g.
/// "com.example.MyApp"), a Windows application's key name under the uninstall
/// registry, a winget/Chocolatey package id, or a Homebrew formula name/cask
/// token. Its presence is also the agent's statement that it *can* patch this
/// installation — the agents' <c>is_patchable</c> requires one for any
/// <c>Script</c> row — so the macOS agent deliberately leaves it null for a
/// cask whose upgrade needs root (a <c>pkg</c> installer, a <c>pkgutil</c>
/// uninstall), which its non-root Homebrew run cannot perform; see
/// <c>system_info::cask_requires_root</c>.
/// <see cref="AvailableVersion"/> is the latest version known to be available
/// independently of any upgrade research (a package manager's own catalog
/// version) — when present alongside a <see cref="PackageManager"/> this system
/// recognizes (see <c>PackageManagerCatalog</c>), it seeds that application's
/// <see cref="Kintsugi.Domain.Entities.UpgradePath"/> directly, without waiting
/// on AI research.
/// <see cref="UpdateAvailable"/> is that manager's own verdict on whether an
/// update is pending for this installation, carried separately because the
/// verdict is reliable where the version is optional: Flatpak often has no
/// version to print for a pending update, and Flatpak and Snap both ship
/// rebuilds under an unchanged version string. Null when the agent had no
/// verdict (the listing failed, or the agent does not report one) — see
/// <see cref="Kintsugi.Domain.Entities.InstalledApplication.UpdateAvailable"/>.
/// <see cref="PerUserOnly"/> is true when the Windows agent saw the application only in per-user installs,
/// so its version depends on who is signed in; the failure reconciler never closes a failure on such a row
/// from the version alone. Null or false for every other entry and agent.
/// The Rust mirror is <c>InstalledApp</c> in each agent's <c>system_info.rs</c>.
/// </summary>
public record ApplicationEntry(
    string Name,
    string Version,
    string? PackageManager = null,
    string? ApplicationIdentifier = null,
    string? AvailableVersion = null,
    bool? UpdateAvailable = null,
    bool? PerUserOnly = null);

/// <summary>
/// One reported operating-system package.
/// </summary>
/// <param name="Name">
/// The <b>source</b> package name — <c>openssl</c>, not <c>libssl3</c>; <c>glibc</c>, not
/// <c>libc6</c>. Distributions track CVEs against source packages and so does OSV: verified
/// against the live API, <c>libssl3</c> answers 0 vulnerabilities on Ubuntu 22.04 where
/// <c>openssl</c> answers 48. Sending binary names would silently under-report nearly
/// everything, so the agent reads <c>${source:Package}</c> from dpkg and derives the name from
/// <c>%{SOURCERPM}</c> for rpm.
/// </param>
/// <param name="Version">The distribution's own version, packaging revision included — that
/// revision is what carries a backported fix, and is the difference between 48 vulnerabilities
/// and 36 for the same upstream 3.0.2.</param>
/// <param name="Source">Which packaging system reported it: <c>dpkg</c>, <c>rpm</c> or <c>apk</c>.</param>
/// <param name="UpdateAvailable">
/// Whether the host's own apt/dnf/zypper pending-update listing named one of this <b>source</b>
/// package's binaries — resolved agent-side, since the listing names binaries
/// (<c>libssl3</c>) and this entry names the source (<c>openssl</c>) they were built from. Null
/// when the agent found no per-package listing to consult at all (pacman, apk, an unrecognized
/// distribution, or a failed check), the same "no answer" null
/// <see cref="ApplicationEntry.UpdateAvailable"/> already carries — see
/// <see cref="Kintsugi.Domain.Entities.InstalledPackage.UpdateAvailable"/> for how a null here is
/// resolved downstream.
/// </param>
/// <param name="UbuntuArchive">Optional archive verified locally for this exact installed source version on Pop!_OS.</param>
public record PackageEntry(string Name, string Version, string Source, bool? UpdateAvailable = null, string? UbuntuArchive = null);

/// <param name="PackageCount">How many operating-system packages were recorded. Reported
/// separately from <paramref name="ApplicationCount"/> because they are separate inventories with
/// separate purposes, and an agent that has started sending packages should be able to see that
/// they arrived.</param>
public record RegisterApplicationsResult(Guid HostId, int ApplicationCount, int PackageCount = 0);
