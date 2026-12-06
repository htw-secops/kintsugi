using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.SecurityAgentInstall;

/// <summary>What one background run did, so the service can log it. No device names or secrets.</summary>
public record InstallMaintenanceResult(int Cached, int Rejected, int Verified, int TimedOut, IReadOnlyList<string> Problems);

/// <summary>
/// The server's own part of installing: fetch the installers the queue is waiting for (each once, hash-checked), and
/// settle the jobs that were reported installed or never reported back. Run about once a minute.
/// </summary>
public record RunSecurityAgentInstallMaintenanceCommand : IRequest<InstallMaintenanceResult>;

public class RunSecurityAgentInstallMaintenanceCommandHandler : IRequestHandler<RunSecurityAgentInstallMaintenanceCommand, InstallMaintenanceResult>
{
    /// <summary>
    /// The device has to be in the vendor's host list by then, or the install does not count. The only report inside the first
    /// minutes is the one sent when the installer exits; the next fresh one comes with the hourly check-in (the report is cached for
    /// 55 minutes), so 30 minutes failed installs that were fine.
    /// </summary>
    public static readonly TimeSpan VerifyWithin = TimeSpan.FromMinutes(90);

    /// <summary>An install that was claimed and never reported is given this long.</summary>
    public static readonly TimeSpan InstallingWithin = TimeSpan.FromMinutes(60);

    private readonly ISecurityAgentInstallRepository _repository;
    private readonly ISecurityAgentRepository _agents;
    private readonly IEnumerable<ISecurityAgentInstallProvider> _providers;
    private readonly IAgentPackageStorage _storage;
    private readonly IUnitOfWork _unitOfWork;
    private readonly TimeProvider _time;

    public RunSecurityAgentInstallMaintenanceCommandHandler(
        ISecurityAgentInstallRepository repository, ISecurityAgentRepository agents, IEnumerable<ISecurityAgentInstallProvider> providers,
        IAgentPackageStorage storage, IUnitOfWork unitOfWork, TimeProvider time)
    {
        _repository = repository;
        _agents = agents;
        _providers = providers;
        _storage = storage;
        _unitOfWork = unitOfWork;
        _time = time;
    }

    public async Task<InstallMaintenanceResult> Handle(RunSecurityAgentInstallMaintenanceCommand request, CancellationToken cancellationToken)
    {
        var problems = new List<string>();
        var (cached, rejected) = await CacheInstallersAsync(problems, cancellationToken);
        var (verified, timedOut) = await SettleJobsAsync(problems, cancellationToken);
        return new InstallMaintenanceResult(cached, rejected, verified, timedOut, problems);
    }

    private async Task<(int Cached, int Rejected)> CacheInstallersAsync(List<string> problems, CancellationToken cancellationToken)
    {
        int cached = 0, rejected = 0;
        foreach (var installer in await _repository.GetInstallersToCacheAsync(cancellationToken))
        {
            var name = InstallHandlerSupport.StorageName(installer);
            var label = $"Installer {installer.Provider} {installer.Version} ({installer.Kind})";
            try
            {
                var provider = InstallHandlerSupport.ProviderFor(_providers, installer.Provider);
                await using var source = await provider.OpenInstallerAsync(installer.Sha256, cancellationToken);
                var (size, sha) = await _storage.SaveAsync(SecurityInstallerStorage.Directory, name, source, cancellationToken);
                if (sha.Equals(installer.Sha256, StringComparison.OrdinalIgnoreCase) && size == installer.SizeBytes)
                {
                    installer.MarkCached(_time.GetUtcNow());
                    cached++;
                }
                else
                {
                    _storage.Delete(SecurityInstallerStorage.Directory, name);
                    installer.Reject("The downloaded file did not match the hash or size the vendor's API reported.");
                    rejected++;
                    problems.Add($"{label} was refused: it does not match the hash the vendor reported. Nothing will install from it.");
                }
            }
            catch (Exception ex) when (ex is ExternalServiceException or IOException)
            {
                _storage.Delete(SecurityInstallerStorage.Directory, name);
                problems.Add($"{label} could not be fetched: {ex.Message}");
            }

            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        return (cached, rejected);
    }

    private async Task<(int Verified, int TimedOut)> SettleJobsAsync(List<string> problems, CancellationToken cancellationToken)
    {
        int verified = 0, timedOut = 0;
        var now = _time.GetUtcNow();

        foreach (var job in await _repository.GetJobsAsync(SecurityInstallStatus.Installing, cancellationToken))
        {
            if (job.LastStartedUtc is { } started && now - started > InstallingWithin)
            {
                job.Fail("installer_timeout", "The agent claimed the install and never reported back.", now);
                timedOut++;
            }
        }

        foreach (var job in await _repository.GetJobsAsync(SecurityInstallStatus.Installed, cancellationToken))
        {
            var row = (await _agents.GetForHostAsync(job.HostId, cancellationToken))
                .FirstOrDefault(r => string.Equals(r.Provider, job.Provider, StringComparison.OrdinalIgnoreCase));

            // Both halves must hold: the agent's own check says ok with a device id, and the vendor knows that device id.
            if (row is { Status: SecurityAgentStatus.Ok, DeviceId: { } deviceId } && row.LastReportedUtc >= job.InstalledUtc)
            {
                try
                {
                    if (await InstallHandlerSupport.ProviderFor(_providers, job.Provider).DeviceExistsAsync(deviceId, cancellationToken))
                    {
                        job.Verify(now);
                        verified++;
                        continue;
                    }
                }
                catch (ExternalServiceException ex)
                {
                    problems.Add($"Could not ask {job.Provider} whether a device is there: {ex.Message}");
                }
            }

            if (job.InstalledUtc is { } installed && now - installed > VerifyWithin)
            {
                job.Fail("verification_timeout", $"The device did not show up in the vendor's host list, with the device id the agent reported, within {(int)VerifyWithin.TotalMinutes} minutes.", now);
                timedOut++;
            }
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return (verified, timedOut);
    }
}
