using System.Text.Json.Serialization;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.SoftwareTitles;

/// <summary>
/// Whether a title's script can act. Travels as its name. Mirrored by hand in the admin UI's Software
/// screen; see <c>.claude/rules/hand-mirrored-dtos.md</c>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SoftwareScriptState
{
    /// <summary>Signed, and implements this title's mode. Agents are given action rows for it.</summary>
    Ready,

    /// <summary>A script exists but nobody has signed it. A package-manager title's remedy is Take + Sign
    /// on Upgrade Scripts; a custom title's is the instructions panel's Sign.</summary>
    Unsigned,

    /// <summary>Signed, but it does not implement <c>--install</c>/<c>--uninstall</c> — a manager script
    /// signed before software titles existed. Take the server-written one and sign it.</summary>
    NoActionMode,

    /// <summary>No script at all yet. A custom title's is researched from the instructions panel.</summary>
    Missing
}

/// <summary>Everything the Software screen shows. Every admin call returns the whole of it, so the
/// screen never has to guess what a change did.</summary>
/// <param name="ResearchNote">Only the Prohibit POST sets it (IP-1296): why the removal script's research did not start
/// after a Prohibited custom title was made, in a sentence. Null for every other answer, and when research did start.</param>
public record SoftwareScreenDto(IReadOnlyList<SoftwareTitleDto> Titles, IReadOnlyList<ScriptSecretSummaryDto> Secrets, string? ResearchNote = null);

/// <param name="Platform">The OS the title is for — "Windows", "macOS" or "Linux" — for a custom title
/// and a package-manager one alike; <paramref name="PackageManager"/> says which kind it is.</param>
/// <param name="PackageManager">The catalog's name for the manager, or null for a custom title.</param>
/// <param name="CompliantCount">Hosts already in the wanted state: detected for Required and
/// Self-service, absent for Prohibited.</param>
/// <param name="PendingCount">Hosts the title applies to that are not yet compliant and have no
/// outstanding failure.</param>
/// <param name="FailedCount">Hosts with an outstanding Failed Updates row for the title's name.</param>
/// <param name="NotApplicableCount">Assigned hosts without the title's package manager.</param>
/// <param name="WaitForPrinters">The uninstall waits until each PC's printers are in place (IP-1092).</param>
/// <param name="Role">The kind of host the title acts on (IP-1141). The counts are of hosts of this role only; the
/// Software screen's switch shows one role's titles at a time.</param>
/// <param name="ExcludedHostNames">Hosts an all-hosts assignment leaves out, sorted (IP-1179). Empty otherwise. They are
/// not in any of the counts.</param>
public record SoftwareTitleDto(
    Guid Id,
    string Name,
    string Platform,
    string? PackageManager,
    string? PackageId,
    string? DetectAs,
    SoftwareMode Mode,
    IReadOnlyList<string> SecretNames,
    bool AssignedToAll,
    IReadOnlyList<string> AssignedHostNames,
    int CompliantCount,
    int PendingCount,
    int FailedCount,
    int NotApplicableCount,
    SoftwareScriptState ScriptState,
    bool WaitForPrinters,
    HostRole Role,
    IReadOnlyList<string> ExcludedHostNames);

/// <summary>A secret as the admin UI sees it: its name, and who set it when. Never its value — the
/// value is write-only, and only an agent's work list carries it.</summary>
/// <param name="HasValue">Always true for a stored secret today (a secret is created by setting it); kept
/// so the screen follows the settings screens' hasX/blank-keeps pattern.</param>
public record ScriptSecretSummaryDto(string Name, bool HasValue, string? UpdatedBy, DateTimeOffset UpdatedUtc);

/// <summary>Where one host stands on one title, as the host page's Install software dialog shows it. Travels as
/// its name; mirrored by hand in the admin UI's <c>enums.dart</c>.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum HostSoftwareState
{
    /// <summary>Detected on the host.</summary>
    Installed,

    /// <summary>The title installs through a package manager the host does not have. Nothing to press.</summary>
    NotApplicable,

    /// <summary>An install was asked for and the host has not picked it up yet.</summary>
    Requested,

    /// <summary>Not installed, with an outstanding Failed Updates row for the title's name.</summary>
    Failed,

    /// <summary>Not installed, and nothing is waiting or has failed.</summary>
    NotInstalled
}

/// <summary>One title the host page can install: Required and Self-service titles for the host's OS, assigned
/// to it or not.</summary>
/// <param name="Assigned">Whether the title's assignment names this host. Unassigned titles can still be pushed,
/// once, to this host alone.</param>
public record HostSoftwareTitleDto(
    Guid Id,
    string Name,
    string? PackageManager,
    SoftwareMode Mode,
    bool Assigned,
    HostSoftwareState State,
    SoftwareScriptState ScriptState);

/// <summary>What the Applications screen's Prohibit dialog shows for one application name: why it cannot be
/// prohibited, or what prohibiting it would do on each OS that has it. Mirrored by hand in the admin UI
/// (<c>prohibit_preview.dart</c>); see <c>.claude/rules/hand-mirrored-dtos.md</c>.</summary>
/// <param name="Refusal">Null when the application may be prohibited; otherwise the sentence to show, with no options.</param>
public record ProhibitPreviewDto(string ApplicationName, string? Refusal, IReadOnlyList<ProhibitOptionDto> Options);

/// <summary>What one click would do on one OS. Worked out on the server and never sent back by the client: the POST
/// recomputes it, so a package id cannot be planted from the browser.</summary>
/// <param name="Source">"packageManager" or "custom" (<see cref="ProhibitPlan.PackageManagerSource"/>, <see cref="ProhibitPlan.CustomSource"/>).</param>
/// <param name="HostCount">End-user hosts on this OS that report the application.</param>
/// <param name="CoveredHostCount">Hosts the title would act on: the winning package id's hosts, or every host for a custom title.</param>
/// <param name="OutsideHostCount"><paramref name="HostCount"/> minus <paramref name="CoveredHostCount"/>: installed some other way.</param>
/// <param name="ExistingTitleId">An end-user title for the same (name, platform) already exists.</param>
public record ProhibitOptionDto(
    string OperatingSystem,
    int HostCount,
    string Source,
    string? PackageManager,
    string? PackageId,
    int CoveredHostCount,
    int OutsideHostCount,
    SoftwareScriptState ScriptState,
    Guid? ExistingTitleId);
