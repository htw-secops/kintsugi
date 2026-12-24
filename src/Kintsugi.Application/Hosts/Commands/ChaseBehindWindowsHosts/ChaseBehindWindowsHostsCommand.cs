using System.Text.Json;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.DeviceInvestigations;
using Kintsugi.Application.HostActivity;
using Kintsugi.Application.HostActivity.Queries.GetHostActivity;
using Kintsugi.Application.PatchFailures;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using MediatR;

namespace Kintsugi.Application.Hosts.Commands.ChaseBehindWindowsHosts;

/// <summary>
/// Raises Patch now, with nobody pressing it, for every Windows PC that is behind the patch baseline and checking in, and
/// asks for the in-place repair install of a PC whose Windows Update keeps offering nothing although it is behind. Run every
/// fifteen minutes by <c>BehindHostChaseBackgroundService</c>. Returns how many requests it raised (runs and repair installs).
/// </summary>
/// <remarks>
/// The rules and their reasons are in src/CLAUDE.md, "Chasing a Windows PC that is behind". In short: the verdict is
/// <see cref="WindowsPatchCompliance"/>'s, computed as the Hosts screen computes it; a run is not raised while an unexpired
/// <c>Windows</c> run exists (which is also the 24-hour re-send, and why this pass and the known-exploited pass never raise
/// two), nor while the OS failure is a full disk, nor while the agent waits out a failed feature upgrade's three days.
/// </remarks>
public record ChaseBehindWindowsHostsCommand : IRequest<int>
{
    /// <summary>The timeline name when the server raised a Patch now because Windows is behind.</summary>
    public const string Requester = "Kintsugi (automatic: Windows is behind)";

    /// <summary>The timeline name when the server asked for the repair install.</summary>
    public const string RepairRequester = "Kintsugi (automatic: Windows Update offers nothing although Windows is behind)";

    /// <summary>A DUE PC is left to the agent's own cycle this long after the baseline's date, then forced.</summary>
    public static readonly TimeSpan DueAfter = TimeSpan.FromDays(3);

    /// <summary>One automatic repair install per PC in this time.</summary>
    public static readonly TimeSpan RepairInstallInterval = TimeSpan.FromDays(14);

    /// <summary>A forced run must have been collected this long ago before a still-empty scan counts as persistent.</summary>
    public static readonly TimeSpan PersistsAfter = TimeSpan.FromHours(24);
}

public class ChaseBehindWindowsHostsCommandHandler : IRequestHandler<ChaseBehindWindowsHostsCommand, int>
{
    private readonly IHostRepository _hosts;
    private readonly IWindowsPatchBaselineRepository _baselines;
    private readonly IPatchFailureRepository _failures;
    private readonly IForcedPatchRunRepository _forcedRuns;
    private readonly ILogCollectionRepository _collections;
    private readonly IDeviceInvestigationRepository _investigations;
    private readonly IHostEventRecorder _events;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ISnipeItAssetSnapshotRepository? _snipe;

    public ChaseBehindWindowsHostsCommandHandler(
        IHostRepository hosts, IWindowsPatchBaselineRepository baselines, IPatchFailureRepository failures,
        IForcedPatchRunRepository forcedRuns, ILogCollectionRepository collections, IDeviceInvestigationRepository investigations,
        IHostEventRecorder events, IUnitOfWork unitOfWork, ISnipeItAssetSnapshotRepository? snipe = null)
    {
        _snipe = snipe;
        _hosts = hosts;
        _baselines = baselines;
        _failures = failures;
        _forcedRuns = forcedRuns;
        _collections = collections;
        _investigations = investigations;
        _events = events;
        _unitOfWork = unitOfWork;
    }

    public async Task<int> Handle(ChaseBehindWindowsHostsCommand request, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var baselines = await _baselines.GetAllAsync(cancellationToken);
        var diskFull = (await _failures.GetAllOutstandingAsync(cancellationToken))
            .Where(f => OperatingSystemUpdateFailure.IsDiskSpace(f.ApplicationName, f.Details))
            .Select(f => f.HostId)
            .ToHashSet();
        var settings = await _investigations.GetSettingsAsync(cancellationToken);
        var repairAllowed = settings is { Enabled: true, ReinstallWindows: true };

        var raised = 0;
        // GetAllAsync leaves out a host whose removal was requested, and so does this.
        var allHosts = await _hosts.GetAllAsync(cancellationToken);

        // IP-1343: a PC in stock and ready to issue is chased the moment it is DUE, not three days later: nobody is using it, so no one
        // is waiting for it. Retiring stock is chased like any PC.
        var stockReady = _snipe is null
            ? new HashSet<Guid>()
            : FleetMembershipRules.Map(allHosts, await _snipe.GetAllAsync(cancellationToken))
                .Where(p => p.Value == FleetMembership.StockReady).Select(p => p.Key).ToHashSet();

        foreach (var host in allHosts)
        {
            if (PlatformBucket.From(host.OperatingSystem) != PlatformBucket.Windows
                || ForcedRunRules.IsServer(host)
                || !ForcedRunRules.IsReachable(host, now))
            {
                continue;
            }

            // Exactly HostDto's call, so this pass and the Hosts screen cannot disagree.
            var verdict = WindowsPatchCompliance.Of(
                host.OperatingSystem, host.OperatingSystemVersionId, host.LastSeenUtc, baselines, now,
                host.RestartRequiredSinceUtc is not null, host.WuScanUpdatesFound, host.WuScanAtUtc);
            if (verdict?.State is not (WindowsPatchCompliance.NonCompliant or WindowsPatchCompliance.DetectionMismatch or WindowsPatchCompliance.Due))
            {
                continue;
            }

            var baseline = BaselineOf(host, baselines);
            if (baseline is null
                || (verdict.Value.State == WindowsPatchCompliance.Due && !stockReady.Contains(host.Id) && now - baseline.EffectiveFromUtc < ChaseBehindWindowsHostsCommand.DueAfter))
            {
                continue;
            }

            var unexpired = await _forcedRuns.GetUnexpiredForHostAsync(host.Id, now, cancellationToken);
            var hasRun = unexpired.Any(r => r.ApplicationName.Equals(PlatformBucket.Windows, StringComparison.OrdinalIgnoreCase));

            if (!hasRun
                && !diskFull.Contains(host.Id)
                && GetHostActivityQueryHandler.FeatureUpgradeRow(host)?.RetryPausedSince is null)
            {
                await _forcedRuns.AddAsync(
                    ForcedPatchRun.Request(host.Id, PlatformBucket.Windows, PlatformBucket.Windows, now, ForcedPatchRun.DefaultLifetime), cancellationToken);
                await _events.PatchNowRequestedAsync(host.Id, PlatformBucket.Windows, ChaseBehindWindowsHostsCommand.Requester, now, cancellationToken);
                raised++;
            }

            if (repairAllowed && verdict.Value.State == WindowsPatchCompliance.DetectionMismatch
                && await ShouldRepairAsync(host, baseline, now, cancellationToken))
            {
                await _collections.AddAsync(
                    LogCollection.Request(
                        host.Id, ChaseBehindWindowsHostsCommand.RepairRequester, RunDeviceInvestigationsCommand.LogPeriodDays,
                        LogCollectionDetail.WarningsAndErrors, now, hardwareCheck: true, actions: [LogCollection.RepairInstallAction]),
                    cancellationToken);
                await _events.LogsRequestedAsync(
                    host.Id, ChaseBehindWindowsHostsCommand.RepairRequester,
                    "An in-place repair install of Windows scheduled, because Windows Update keeps offering nothing", now, cancellationToken);
                raised++;
            }
        }

        if (raised > 0)
        {
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        return raised;
    }

    /// <summary>The baseline row the verdict was judged against (the PC's build), or null.</summary>
    private static WindowsPatchBaseline? BaselineOf(Host host, IReadOnlyList<WindowsPatchBaseline> baselines)
    {
        var text = host.OperatingSystemVersionId?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        if (text.StartsWith("10.0.", StringComparison.Ordinal))
        {
            text = text[5..];
        }

        var build = text.Split('.')[0];
        return baselines.FirstOrDefault(b => b.Build == build);
    }

    private async Task<bool> ShouldRepairAsync(Host host, WindowsPatchBaseline baseline, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Something on the PC explains why Windows Update offers nothing: that is for a person, not a reinstall.
        if ((host.WuUseWsusServer == true && !string.IsNullOrWhiteSpace(host.WuWsusServer))
            || host.WuDeferQualityUpdatesDays is > 0
            || host.WuPauseQualityUpdates == true
            || host.WuPauseFeatureUpdates == true
            || FeatureUpgradeOfferedOrInstalling(host.WindowsUpdateStateJson))
        {
            return false;
        }

        // A Patch now was carried out at least a day ago, after the baseline shipped, and a search made after it still found nothing.
        var collected = await _forcedRuns.GetLatestCollectedAsync(host.Id, PlatformBucket.Windows, cancellationToken);
        if (collected?.CollectedUtc is not { } at
            || now - at < ChaseBehindWindowsHostsCommand.PersistsAfter
            || at < baseline.EffectiveFromUtc
            || host.WuScanAtUtc is not { } scan || scan <= at)
        {
            return false;
        }

        // One open collection per PC, as the investigation ladder and Collect logs keep it: try again next pass.
        if (await _collections.GetOpenForHostAsync(host.Id, cancellationToken) is { } open && open.IsActiveAt(now))
        {
            return false;
        }

        return !await _collections.HasRepairInstallSinceAsync(host.Id, now - ChaseBehindWindowsHostsCommand.RepairInstallInterval, cancellationToken);
    }

    /// <summary>An offered upgrade (it has a title) or one installing moves the build by itself, so nothing needs repairing.</summary>
    private static bool FeatureUpgradeOfferedOrInstalling(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("pendingFeatureUpgrade", out var upgrade)
                || upgrade.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var titled = upgrade.TryGetProperty("title", out var title)
                && title.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(title.GetString());
            var installing = upgrade.TryGetProperty("installing", out var flag) && flag.ValueKind == JsonValueKind.True;
            return titled || installing;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
