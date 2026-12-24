using System.Text.Json;
using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.PatchFailures;
using Kintsugi.Application.RestartPolicy;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Hosts.Commands.CreateHost;

public class CreateHostCommandHandler : IRequestHandler<CreateHostCommand, CreateHostResult>
{
    private readonly IHostRepository _hostRepository;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ICheckInLoadBalancer _loadBalancer;
    private readonly IPatchFailureRepository _failures;
    private readonly IRestartPolicyRepository _restartPolicy;
    private readonly IWindowsPatchBaselineRepository _baselines;
    private readonly ILocationSettingsRepository _locationSettings;
    private readonly IDistroCveStatusRepository? _findings;

    public CreateHostCommandHandler(
        IHostRepository hostRepository, IUnitOfWork unitOfWork, ICheckInLoadBalancer loadBalancer, IPatchFailureRepository failures,
        IRestartPolicyRepository restartPolicy, IWindowsPatchBaselineRepository baselines, ILocationSettingsRepository locationSettings,
        IDistroCveStatusRepository? findings = null)
    {
        _findings = findings;
        _locationSettings = locationSettings;
        _baselines = baselines;
        _restartPolicy = restartPolicy;
        _hostRepository = hostRepository;
        _unitOfWork = unitOfWork;
        _loadBalancer = loadBalancer;
        _failures = failures;
    }

    public async Task<CreateHostResult> Handle(CreateHostCommand request, CancellationToken cancellationToken)
    {
        var suggestedCheckInMinute = _loadBalancer.RecordCheckIn(request.SerialNumber, request.CheckInMinute);

        // A heartbeat cannot renew a build that the agent no longer supplies. Derive from
        // the incoming facts alone, even when the host retains older facts for display.
        DateTimeOffset? osReported = OperatingSystemSubject.Derive(request.OperatingSystem, request.OperatingSystemId,
            request.OperatingSystemVersionId)?.Version != null ? DateTimeOffset.UtcNow : null;
        // Never inherit a component verdict from an earlier check-in or another OS.
        bool? iis = osReported != null && string.IsNullOrWhiteSpace(request.OperatingSystemId) &&
            PlatformBucket.From(request.OperatingSystem) == PlatformBucket.Windows &&
            request.WindowsUpdateState is { ValueKind: JsonValueKind.Object } state &&
            state.TryGetProperty("iisWebServerInstalled", out var feature) &&
            feature.ValueKind is JsonValueKind.True or JsonValueKind.False ? feature.GetBoolean() : null;
        var existing = await _hostRepository.GetBySerialNumberAsync(request.SerialNumber, cancellationToken);

        if (existing is not null)
        {
            // Reregister can *change* the hostname — a renamed machine keeps its serial number — so
            // this branch reaches the same unique index the insert below does.
            await ReclaimHostnameAsync(request.Hostname, existing.Id, cancellationToken);

            var previousOs = OperatingSystemSubject.Derive(existing);
            existing.Reregister(
                request.Hostname,
                request.OperatingSystem,
                request.IpAddress,
                request.OperatingSystemUpdateAvailable,
                request.OperatingSystemLatestVersion,
                request.AgentVersion,
                request.OperatingSystemId,
                request.OperatingSystemVersionId,
                request.RestartRequired,
                request.RestartBecause);
            await _hostRepository.RecordOperatingSystemAsync(existing.Id, osReported,
                previousOs != OperatingSystemSubject.Derive(existing), iis, cancellationToken);
            existing.RecordLoggedInUser(request.LoggedInUser);
            existing.RecordWindowsUpdateState(request.WindowsUpdateState?.GetRawText());
            existing.RecordTrayRunning(request.TrayRunning);
            existing.RecordDiskEncryption(request.DiskEncryption, DateTimeOffset.UtcNow);
            existing.RecordRole(request.IsServer);
            // Before the answer is decided below, so a run that finished after a Do now clears it on this same check-in.
            existing.RecordServerRunFinished(request.ServerRunFinishedUtc, DateTimeOffset.UtcNow);
            existing.RecordLastBoot(request.LastBootUtc, DateTimeOffset.UtcNow);
            existing.RecordRunningKernel(request.RunningKernel);
            existing.RecordWindowsUpdate(request.WindowsUpdate);
            existing.RecordHardwareInventory(request.HardwareInventory?.ToJson(), DateTimeOffset.UtcNow);
            existing.RecordPublicIpAddress(request.PublicIpAddress);
            if (request.OperatingSystemUpdateAvailable == false)
            {
                await CloseOperatingSystemFailuresAsync(existing.Id, cancellationToken);
            }

            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return new CreateHostResult(await ForAgentAsync(existing, cancellationToken), WasCreated: false, suggestedCheckInMinute, await RestartPolicyFor(existing, cancellationToken))
            {
                ServerPatching = ServerPatchingDto.For(existing, DateTimeOffset.UtcNow),
                Location = Location.LocationPolicyResolver.For(existing, await _locationSettings.GetAsync(cancellationToken)),
                ExplainPackages = await ExplainPackagesAsync(existing, cancellationToken),
            };
        }

        await ReclaimHostnameAsync(request.Hostname, selfId: null, cancellationToken);

        var host = new Host(
            request.Hostname,
            request.SerialNumber,
            request.OperatingSystem,
            request.IpAddress,
            request.OperatingSystemUpdateAvailable,
            request.OperatingSystemLatestVersion,
            request.AgentVersion,
            request.OperatingSystemId,
            request.OperatingSystemVersionId);
        host.RecordRestartState(request.RestartRequired, request.RestartBecause, DateTimeOffset.UtcNow);
        host.RecordLoggedInUser(request.LoggedInUser);
        host.RecordWindowsUpdateState(request.WindowsUpdateState?.GetRawText());
        host.RecordTrayRunning(request.TrayRunning);
        host.RecordDiskEncryption(request.DiskEncryption, DateTimeOffset.UtcNow);
        host.RecordRole(request.IsServer);
        host.RecordServerRunFinished(request.ServerRunFinishedUtc, DateTimeOffset.UtcNow);
        host.RecordLastBoot(request.LastBootUtc, DateTimeOffset.UtcNow);
        host.RecordRunningKernel(request.RunningKernel);
        host.RecordWindowsUpdate(request.WindowsUpdate);
        host.RecordHardwareInventory(request.HardwareInventory?.ToJson(), DateTimeOffset.UtcNow);
        host.RecordPublicIpAddress(request.PublicIpAddress);
        host.RecordHeartbeat(HostStatus.Online);

        await _hostRepository.AddAsync(host, cancellationToken);
        await _hostRepository.RecordOperatingSystemAsync(host.Id, osReported, systemChanged: false, iis, cancellationToken);
        await _unitOfWork.SaveChangesAsync(cancellationToken);

        // A new server is in Manual, so this says "not now" until an administrator sets a mode or presses Do now.
        return new CreateHostResult(await ForAgentAsync(host, cancellationToken), WasCreated: true, suggestedCheckInMinute, await RestartPolicyFor(host, cancellationToken))
        {
            ServerPatching = ServerPatchingDto.For(host, DateTimeOffset.UtcNow),
            Location = Location.LocationPolicyResolver.For(host, await _locationSettings.GetAsync(cancellationToken)),
        };
    }

    /// <summary>The source packages on this Linux host with a known-exploited or critical finding, worst first, at most ten
    /// (IP-1341). Read from the stored OSV matches, so it costs one query and asks nothing of OSV or NVD.</summary>
    private async Task<IReadOnlyList<string>> ExplainPackagesAsync(Host host, CancellationToken cancellationToken)
    {
        if (_findings is null || string.IsNullOrWhiteSpace(host.OperatingSystemId)) return [];
        var own = OsvEcosystem.For(host.OperatingSystemId, host.OperatingSystemVersionId);
        var ubuntu = OsvEcosystem.UbuntuArchiveFor(host.OperatingSystemId, host.OperatingSystemVersionId) is null
            ? null : OsvEcosystem.For("ubuntu", host.OperatingSystemVersionId);
        var ecosystems = new[] { own, ubuntu }.Where(e => e is not null).Cast<string>().Distinct().ToList();
        if (ecosystems.Count == 0) return [];

        var archive = OsvEcosystem.UbuntuArchiveFor(host.OperatingSystemId, host.OperatingSystemVersionId);
        return (await _findings.GetHostPackageFindingsAsync([host.Id], ecosystems, cancellationToken))
            // A derivative's packages count only where verified against its base's archive, as everywhere else.
            .Where(f => archive is null || f.Ecosystem != ubuntu || f.Archive == archive)
            .GroupBy(f => f.SourcePackage, StringComparer.Ordinal)
            .OrderByDescending(g => g.Any(f => f.KnownExploited)).ThenByDescending(g => g.Max(f => f.CvssBaseScore ?? 0))
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => g.Key)
            .Take(CreateHostResult.MaxExplainedPackages)
            .ToList();
    }

    /// <summary>The restart policy this host's agent is to follow, resolved here from its department, which never leaves the
    /// server. Only Windows hosts get one: only the Windows agent restarts anything.</summary>
    private async Task<HostRestartPolicyDto?> RestartPolicyFor(Host host, CancellationToken cancellationToken)
    {
        if (PlatformBucket.From(host.OperatingSystem) != PlatformBucket.Windows)
        {
            return null;
        }

        var settings = await _restartPolicy.GetSettingsAsync(cancellationToken) ?? RestartPolicySettings.Defaults();
        var now = DateTimeOffset.UtcNow;
        var urgent = RestartUrgency.IsUrgent(host.OperatingSystem, host.OperatingSystemVersionId, host.Role == HostRole.Server, await _baselines.GetAllAsync(cancellationToken), now);
        return RestartPolicyResolver.For(host.Department, settings, await _restartPolicy.GetRulesAsync(cancellationToken), urgent);
    }

    /// <summary>
    /// Closes the host's outstanding operating-system update failures ("macOS", "Windows", "Linux") when its own
    /// search has just found nothing pending: whatever failed is installed now, or is no longer offered.
    /// </summary>
    /// <remarks>
    /// Before this, only the agent's success report (<c>ReportOperatingSystemPatchedCommandHandler</c>) closed one,
    /// and that comes only from an install Kintsugi ran. A Windows PC that installed the update through Windows' own
    /// schedule, or whose failure was the 26H2 feature upgrade the agent stopped offering in 0.40.0, kept its row on
    /// Failed Updates for good (two such on 1 Dec 2026). The reconciler cannot do this, since an OS update is never
    /// in the application inventory. Only an explicit false counts: null is an agent whose search failed or that
    /// does not report, and says nothing. The check-in and the install run on the agent's one service thread, so a
    /// failure reported after this search is not closed by it.
    /// </remarks>
    private async Task CloseOperatingSystemFailuresAsync(Guid hostId, CancellationToken cancellationToken)
    {
        foreach (var failure in await _failures.GetOutstandingForHostAsync(hostId, cancellationToken))
        {
            // Not the agent's feature-upgrade repair: no ordinary update waiting says nothing about an upgrade Windows Update
            // will not offer. Those close when the agent next installs a Windows update (ReportOperatingSystemPatched).
            if (OperatingSystemUpdateFailure.IsOperatingSystem(failure.ApplicationName)
                && !OperatingSystemUpdateFailure.IsFeatureUpgradeRepair(failure.ApplicationName, failure.Details))
            {
                failure.Resolve(PatchFailureResolution.FalsePositiveAutoResolved);
            }
        }
    }

    /// <summary>
    /// The check-in answer for this host's agent. A Windows host also hears whether its build is no longer serviced
    /// (<see cref="WindowsPatchCompliance.UnsupportedOs"/>), which is what lets the Windows agent upgrade it from Kintsugi's
    /// ISO when Windows Update will not (<c>feature_repair.rs</c>, IP-1125): the rule stays here, in one place. Judged as of
    /// now, since the host is checking in: the stale rule does not apply.
    /// </summary>
    private async Task<HostDto> ForAgentAsync(Host host, CancellationToken cancellationToken)
    {
        var dto = ForAgent(HostDto.FromEntity(host));
        if (PlatformBucket.From(host.OperatingSystem) != PlatformBucket.Windows)
        {
            return dto;
        }

        var now = DateTimeOffset.UtcNow;
        var verdict = WindowsPatchCompliance.Of(host.OperatingSystem, host.OperatingSystemVersionId, now, await _baselines.GetAllAsync(cancellationToken), now);
        return dto with { WindowsNoLongerServiced = verdict?.State == WindowsPatchCompliance.UnsupportedOs };
    }

    /// <summary>The check-in answer without the inventory details: they are set by administrators for the Hosts page,
    /// the agent has no use for them, and the short name is a person's name that need not leave the server. Without the
    /// patch-mode fields too (IP-1130), which the agent reads from <see cref="CreateHostResult.ServerPatching"/>.</summary>
    private static HostDto ForAgent(HostDto dto) => dto with
    {
        Organization = null,
        Department = null,
        Location = null,
        Model = null,
        AssignedShortName = null,
        HasAssignedPerson = false,
        WindowsUpdateState = null,
        WindowsUpgrade = null,
        HardwareInventory = null,
        HardwareInventoryReportedUtc = null,
        Asset = null,
        // IP-1130: the agent hears about patching from the top-level ServerPatching alone. Null leaves these out of the JSON
        // (HostDto's JsonIgnore), so an end-user device's answer carries nothing it did not before.
        PatchMode = null,
        PatchWindow = null,
        PatchRunRequestedUtc = null,
        PatchRunPending = null,
        LastServerRunFinishedUtc = null,
        // IP-1131: the agent sent it; it has no use for it back.
        LastBootUtc = null,
        RunningKernel = null,
    };

    /// <summary>
    /// Frees the hostname before inserting under it, for the one case where a machine comes back
    /// with a different identity than the one it left with: an admin removed the host, and it is
    /// now re-registering under a serial number no row holds.
    ///
    /// That happens more readily than it looks. Removal is two-phase — RequestHostRemoval only
    /// soft-deletes (<see cref="Host.DeletedAtUtc"/>), and the row is not actually deleted until the
    /// agent confirms it uninstalled itself, which an agent that cannot authenticate never does. So
    /// the row lingers, invisible on the hosts list but still owning its name in a unique index. Add
    /// a re-imaged machine, or a Windows/Linux host whose serial moved between rungs of its
    /// fallback chain (see the Windows agent's choose_serial_number), and the insert below collides
    /// with a row nobody can see. Unhandled, that is a 500 on a route agents call unattended every
    /// hour, and the only clue is a constraint name in the server log.
    ///
    /// Deliberately narrow. It fires only when no row matched the reported serial number, so the
    /// ordinary removal flow is untouched: a host re-registering under the *same* serial still finds
    /// its own row above, still carries RemovalRequested, and is still told to uninstall itself
    /// rather than being quietly resurrected here. And a hostname held by a host that is *not*
    /// removed is a genuine collision between two live machines — two hosts really do claim one
    /// name, and silently deleting either one's record would be the wrong call to make on an agent's
    /// say-so, so it is reported instead.
    /// </summary>
    private async Task ReclaimHostnameAsync(string hostname, Guid? selfId, CancellationToken cancellationToken)
    {
        var holder = await _hostRepository.GetByHostnameAsync(hostname, cancellationToken);
        if (holder is null || holder.Id == selfId)
        {
            return;
        }

        if (holder.DeletedAtUtc is null)
        {
            throw new ConflictException(
                $"Hostname '{hostname}' is already registered to a different host (serial number '{holder.SerialNumber}'). " +
                "Two machines cannot share a hostname; rename one, or remove the host that no longer exists.");
        }

        // A hard delete, which is what the soft-deleted row was always headed for. Installed
        // applications go with it: installed_applications cascades on HostId, so the removed host's
        // inventory does not outlive it (see InstalledApplicationConfiguration).
        await _hostRepository.DeleteAsync(holder, cancellationToken);
    }
}
