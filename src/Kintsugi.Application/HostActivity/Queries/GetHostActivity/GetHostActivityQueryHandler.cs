using System.Text.Json;
using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Hosts;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.HostActivity.Queries.GetHostActivity;

public class GetHostActivityQueryHandler : IRequestHandler<GetHostActivityQuery, HostActivityDto>
{
    /// <summary>The timeline shows the newest this many; retention keeps the rest in the table.</summary>
    public const int MaxEvents = 500;

    private readonly IHostRepository _hosts;
    private readonly IHostEventRepository _events;
    private readonly IHostActivitySettingsRepository _settings;
    private readonly IInstalledApplicationRepository _applications;
    private readonly IPatchFailureRepository _failures;
    private readonly IBitLockerKeyRepository? _bitLockerKeys;

    /// <param name="bitLockerKeys">For the "Key not escrowed" signal (IP-1158). Optional so a test that does not ask about
    /// keys need not supply one; the container always does.</param>
    public GetHostActivityQueryHandler(
        IHostRepository hosts,
        IHostEventRepository events,
        IHostActivitySettingsRepository settings,
        IInstalledApplicationRepository applications,
        IPatchFailureRepository failures,
        IBitLockerKeyRepository? bitLockerKeys = null)
    {
        _bitLockerKeys = bitLockerKeys;
        _hosts = hosts;
        _events = events;
        _settings = settings;
        _applications = applications;
        _failures = failures;
    }

    public async Task<HostActivityDto> Handle(GetHostActivityQuery request, CancellationToken cancellationToken)
    {
        var host = await _hosts.GetByIdAsync(request.HostId, cancellationToken);
        if (host is null || host.DeletedAtUtc is not null)
        {
            throw new NotFoundException($"No host was found with id '{request.HostId}'.");
        }

        var now = DateTimeOffset.UtcNow;
        var events = await _events.GetForHostAsync(host.Id, MaxEvents, cancellationToken);
        var retention = (await _settings.GetAsync(cancellationToken))?.RetentionMonths ?? HostActivitySettings.DefaultRetentionMonths;

        var hostFailures = (await _failures.GetAllAsync(cancellationToken))
            .Where(f => f.HostId == host.Id)
            .ToList();
        var openFailures = hostFailures
            .Where(f => f.Resolution == PatchFailureResolution.Outstanding)
            .OrderByDescending(f => f.LastFailedUtc)
            .ToList();
        var failingNames = openFailures.Select(f => f.ApplicationName).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var pending = new List<PendingUpdateDto>();
        if (host.OperatingSystemUpdateAvailable == true)
        {
            var osName = OperatingSystemName(host.OperatingSystem);
            pending.Add(new PendingUpdateDto(osName, "OperatingSystem", host.OperatingSystem, host.OperatingSystemLatestVersion, failingNames.Contains(osName)));
        }

        if (FeatureUpgradeRow(host) is { } upgrade)
        {
            pending.Add(upgrade);
        }

        var apps = await _applications.GetByHostIdAsync(host.Id, cancellationToken);
        // An application installed for one person only is served no update (IP-1176), and its agent never says one is
        // pending, so it is listed here only once Kintsugi has tried and failed on it, with the note saying why it stopped.
        var everFailed = hostFailures.Select(f => f.ApplicationName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        pending.AddRange(apps
            .Where(a => a.UpdateAvailable == true || (a.PerUserOnly && everFailed.Contains(a.Name)))
            .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .Select(a => new PendingUpdateDto(
                a.Name, "Application", a.Version, null, failingNames.Contains(a.Name), a.PerUserOnly ? PerUserOnlyNote : null)));

        var patched = events
            .Where(e => e.Kind is HostEventKind.ApplicationPatched or HostEventKind.OperatingSystemPatched)
            .ToList();

        var keys = _bitLockerKeys is null ? [] : await _bitLockerKeys.GetForHostAsync(host.Id, cancellationToken) ?? [];
        return new HostActivityDto(
            host.Id,
            host.Hostname,
            host.OperatingSystem,
            host.AgentVersion,
            host.StatusAt(now).ToString(),
            host.LastSeenUtc,
            retention,
            events.Select(e => new HostEventDto(e.Id, e.OccurredUtc, e.Kind.ToString(), e.Subject, e.FromVersion, e.ToVersion, e.Actor, e.Detail, e.Count)).ToList(),
            pending,
            openFailures,
            patched.Count == 0 ? null : patched.Max(e => e.OccurredUtc),
            patched.Count(e => e.OccurredUtc >= now.AddDays(-30)),
            host.RestartRequiredSinceUtc,
            host.RestartRequiredBecause,
            host.LastLoggedInUser,
            Hosts.HostDto.RecoveryKeyEscrowOf(host.OperatingSystem, host.DiskEncryption, keys.Any(k => k.IsCurrent)));
    }

    /// <summary>What a pending application installed for one person only says (IP-1176): Kintsugi serves it no update.</summary>
    public const string PerUserOnlyNote =
        "Installed for one person only, so Kintsugi does not update it: it updates itself, the person updates it in the app, or reinstall it for the whole PC.";

    /// <summary>
    /// The Windows feature upgrade the agent says it is moving this host to, and where it stands: the
    /// <c>pendingFeatureUpgrade</c> object inside <see cref="Host.WindowsUpdateStateJson"/>, written by the Windows agent's
    /// <c>feature_update::report</c> (<c>target</c>, optional <c>title</c>, <c>waiting</c> and <c>installing</c>). The
    /// agent's own update search finds the upgrade but never reported it, so a PC waiting for "Windows 11, version 26H2"
    /// read as if Kintsugi had not seen it (10 Dec 2026). When Windows Update offers none (no <c>title</c>), the reason is
    /// <see cref="FeatureUpgradeStatus.Describe"/>'s, from the agent's separate <c>featureUpgrade</c> report of why, when it
    /// has one. Null when the agent reports none: no target, the target reached, an agent too old to say, or JSON this
    /// cannot read. Never marked failed, since a failed upgrade is filed under "Windows" with every other Windows update;
    /// the agent's reason says when it is waiting out a retry.
    /// </summary>
    public static PendingUpdateDto? FeatureUpgradeRow(Host host)
    {
        if (host.WindowsUpdateStateJson is not { } json)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("pendingFeatureUpgrade", out var upgrade)
                || upgrade.ValueKind != JsonValueKind.Object
                || Text(upgrade, "target") is not { } target)
            {
                return null;
            }

            var installing = upgrade.TryGetProperty("installing", out var flag) && flag.ValueKind == JsonValueKind.True;
            var title = Text(upgrade, "title");
            var why = title is null ? FeatureUpgradeStatus.Describe(json, host.OperatingSystem) : null;
            var pausedSince = installing ? null : RetryPausedSince(upgrade);
            var note = installing
                ? "Installing now. A restart finishes it."
                : (why ?? Text(upgrade, "waiting")) is { } waiting
                    ? Sentence(waiting)
                    : "Due: Kintsugi starts it straight after the check-in.";
            if (pausedSince is not null)
            {
                note += " Patch now lifts the three-day wait and tries it again straight away.";
            }

            return new PendingUpdateDto(
                "Windows", "FeatureUpgrade", host.OperatingSystem, title ?? $"Release {target}", false, note, installing, pausedSince);
        }
        catch (JsonException)
        {
            return null;
        }

        static string? Text(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
                ? value.GetString()!.Trim()
                : null;

        // Epoch seconds from the agent's feature_update::Report::retry_paused_since; anything else is read as no wait.
        static DateTimeOffset? RetryPausedSince(JsonElement element) =>
            element.TryGetProperty("retryPausedSince", out var value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt64(out var seconds)
            && seconds > 0
            && seconds < 253402300800 // DateTimeOffset's own limit, year 9999
                ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                : null;

        // The agent's reasons are clauses written for its log ("the ordinary Windows updates waiting go in first").
        static string Sentence(string clause) => char.ToUpperInvariant(clause[0]) + clause[1..] + (clause.EndsWith('.') ? "" : ".");
    }

    /// <summary>The name the failure queue uses for the operating system, so a pending OS update
    /// can be matched to its open failure.</summary>
    public static string OperatingSystemName(string? operatingSystem)
    {
        var os = operatingSystem ?? string.Empty;
        if (os.Contains("Windows", StringComparison.OrdinalIgnoreCase))
        {
            return "Windows";
        }

        if (os.Contains("mac", StringComparison.OrdinalIgnoreCase) || os.Contains("darwin", StringComparison.OrdinalIgnoreCase))
        {
            return "macOS";
        }

        return os.Length == 0 ? "Operating system" : "Linux";
    }
}
