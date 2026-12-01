namespace Kintsugi.Domain.Entities;

/// <summary>
/// What a Windows agent says about why a host is or is not getting updates: the Windows Update policy on the
/// machine and the last update scan, both read-only (the agent never changes a setting). Every field is nullable
/// because a missing policy key is the common case, and "not set" is an answer: a host with no WSUS policy reports
/// no <see cref="WsusServer"/>. Build and revision are not here, the server already has them as
/// <c>Host.OperatingSystemVersionId</c>.
/// </summary>
/// <remarks>The policy is the registry's own: <c>HKLM\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate</c>, with
/// <c>UseWUServer</c> and <c>NoAutoUpdate</c> from its <c>AU</c> subkey, where Windows keeps them. Mirrored by
/// <c>update_diagnostics.rs</c> in the Windows agent (see .claude/rules/hand-mirrored-dtos.md). <see cref="DeferQualityUpdatesDays"/> is a
/// <c>long</c> because the agent reads it as an unsigned 32-bit registry dword: any value Windows stores must bind, or the
/// check-in is refused with a 400 and the host never registers. <see cref="Host.RecordWindowsUpdate"/> keeps one out of range as unknown.</remarks>
public sealed record WindowsUpdateReport(
    string? WsusServer = null,
    bool? UseWsusServer = null,
    bool? DeferQualityUpdates = null,
    long? DeferQualityUpdatesDays = null,
    string? TargetReleaseVersion = null,
    bool? NoAutoUpdate = null,
    bool? PauseQualityUpdates = null,
    bool? PauseFeatureUpdates = null,
    WindowsUpdateScan? Scan = null);

/// <summary>The last update search the agent ran: when, Windows' own result code (2 is "succeeded") and how many
/// updates it found. <see cref="LastDetectUtc"/> is Windows' own record of its last successful detection, which
/// says whether the machine scans at all, apart from what this agent just asked.</summary>
public sealed record WindowsUpdateScan(
    DateTimeOffset ScannedAtUtc,
    int ResultCode,
    int UpdatesFound,
    DateTimeOffset? LastDetectUtc = null);
