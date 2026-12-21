using System.Text.RegularExpressions;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

/// <summary>Older registrations retained the last non-null revision. A heartbeat, or even
/// the registration alone, cannot date that revision. Require a separately received copy
/// of Windows Update history, the same full build and a subsequent boot.</summary>
internal static partial class KevWindowsHistory
{
    // These values come from separate requests. Tie an independent installed-state
    // read to a successful post-boot search and the same Windows build registration.
    private static readonly TimeSpan ReportWindow = TimeSpan.FromMinutes(5);

    public static HostUpdateHistoryEntry? InstalledFramework(KevHost host, IEnumerable<HostUpdateHistoryEntry> history,
        DateTimeOffset now)
    {
        var after = now + KevExposureRefresh.Interval - KevInventoryBuilder.InventoryMaxAge;
        if (host.Platform != "windows" || host.Receipt is not { OperatingSystemUtc: { } received } receipt ||
            !receipt.HasCurrentRegistration() || host.NoUpdatesScanUtc is not { } scan || host.BootUtc is not { } boot ||
            boot >= scan || scan <= after || scan > received || received - scan > ReportWindow || received > now ||
            OperatingSystemSubject.Derive(host.Os, host.OsId, host.OsVersion) is not { Version: { } version } ||
            WindowsKevEvidence.ParseVersion(version) is not { } build ||
            !host.Os!.EndsWith($"({build.Build})", StringComparison.Ordinal)) return null;

        var entries = history.Where(h => h.HostId == host.Id).ToArray();
        var latest = entries.Where(h => h.Title.Contains("framework", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(h => h.OccurredUtc).FirstOrDefault();
        if (latest is not { Operation: UpdateHistoryOperation.Install, Result: UpdateHistoryResult.Succeeded,
                InstalledOnBuild: { } observed, UpdatedAtUtc: null, ErrorCode: null } ||
            observed != host.OsVersion || !Guid.TryParseExact(latest.UpdateId, "D", out var update) || update == Guid.Empty ||
            latest.OccurredUtc >= boot || latest.OccurredUtc <= host.LastFrameworkOfferUtc ||
            latest.CreatedAtUtc < received || latest.CreatedAtUtc > now ||
            latest.CreatedAtUtc - received > ReportWindow || latest.Title.Length < 7 ||
            string.CompareOrdinal(latest.Title[..7], latest.OccurredUtc.UtcDateTime.ToString(
                "yyyy-MM", System.Globalization.CultureInfo.InvariantCulture)) > 0) return null;
        if (entries.Any(e => e != latest && e.OccurredUtc >= latest.OccurredUtc &&
            (e.Operation == UpdateHistoryOperation.Uninstall || e.Title.Contains("framework", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(e.UpdateId, latest.UpdateId, StringComparison.OrdinalIgnoreCase)))) return null;
        return latest;
    }

    [GeneratedRegex(@"\A20[0-9]{2}-(?:0[1-9]|1[0-2]) (?:Security|Preview) Update \(KB[0-9]{6,8}\) \((?<build>[1-9][0-9]{3,5}\.[0-9]{1,9})\)\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex QualityUpdate();

    [GeneratedRegex(@"(?:\([0-9]{4,6}\.[0-9]+\)|(?:Cumulative|Feature) Update (?:for|to) Windows|^20[0-9]{2}-[0-9]{2} (?:Security|Preview) Update\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PossibleBuildChange();

    public static DateTimeOffset? CorroboratedAt(KevHost host, IEnumerable<HostUpdateHistoryEntry> history, DateTimeOffset now)
    {
        var after = now + KevExposureRefresh.Interval - KevInventoryBuilder.InventoryMaxAge;
        if (host.Receipt != null || host.Platform != "windows" ||
            host.RegistrationUtc is not { } registered || registered <= after || registered > now ||
            host.BootUtc is not { } boot || boot > registered ||
            OperatingSystemSubject.Derive(host.Os, host.OsId, host.OsVersion) is not { Version: { } version } ||
            WindowsKevEvidence.ParseVersion(version) is not { } build ||
            !host.Os!.EndsWith($"({build.Build})", StringComparison.Ordinal)) return null;

        // Require the latest possible build change to be an unambiguous, successful install.
        // A newer revision, uninstall, malformed title or partial install invalidates it.
        var entries = history.Where(h => h.HostId == host.Id).ToArray();
        var latest = entries.Where(h => PossibleBuildChange().IsMatch(h.Title))
            .OrderByDescending(h => h.OccurredUtc).FirstOrDefault();
        if (latest is not { Operation: UpdateHistoryOperation.Install, Result: UpdateHistoryResult.Succeeded,
                UpdatedAtUtc: null, ErrorCode: null } ||
            !Guid.TryParseExact(latest.UpdateId, "D", out var update) || update == Guid.Empty ||
            latest.OccurredUtc >= boot || latest.CreatedAtUtc < boot ||
            latest.CreatedAtUtc <= after || latest.CreatedAtUtc > now ||
            (latest.CreatedAtUtc - registered).Duration() > Host.OnlineWindow ||
            QualityUpdate().Match(latest.Title) is not { Success: true } match ||
            string.CompareOrdinal(latest.Title[..7], latest.OccurredUtc.UtcDateTime.ToString(
                "yyyy-MM", System.Globalization.CultureInfo.InvariantCulture)) > 0 ||
            "10.0." + match.Groups["build"].Value != version) return null;
        if (entries.Any(e => e != latest && e.OccurredUtc >= latest.OccurredUtc &&
            (string.Equals(e.UpdateId, latest.UpdateId, StringComparison.OrdinalIgnoreCase) ||
             e.Operation == UpdateHistoryOperation.Uninstall || PossibleBuildChange().IsMatch(e.Title)))) return null;

        return registered < latest.CreatedAtUtc ? registered : latest.CreatedAtUtc;
    }
}
