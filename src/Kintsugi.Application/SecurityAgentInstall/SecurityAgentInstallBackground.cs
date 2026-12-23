using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.FalconTagging;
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
    private readonly IFalconSettingsRepository _falconSettings;
    private readonly IDeviceInvestigationRepository _alertSettings;
    private readonly IChatWebhookClient _chat;

    public RunSecurityAgentInstallMaintenanceCommandHandler(
        ISecurityAgentInstallRepository repository, ISecurityAgentRepository agents, IEnumerable<ISecurityAgentInstallProvider> providers,
        IAgentPackageStorage storage, IUnitOfWork unitOfWork, TimeProvider time,
        IFalconSettingsRepository falconSettings, IDeviceInvestigationRepository alertSettings, IChatWebhookClient chat)
    {
        _falconSettings = falconSettings;
        _alertSettings = alertSettings;
        _chat = chat;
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
        var pass = new FalconPass();
        var (cached, rejected) = await CacheInstallersAsync(problems, pass, cancellationToken);
        var (verified, timedOut) = await SettleJobsAsync(problems, pass, cancellationToken);
        await ReportConnectionAsync(pass, problems, cancellationToken);
        return new InstallMaintenanceResult(cached, rejected, verified, timedOut, problems);
    }

    /// <summary>What this pass learned about the Falcon connection: a call that worked, and the last failure's words.</summary>
    private sealed class FalconPass
    {
        public bool Worked { get; set; }
        public string? Failure { get; set; }
        public FalconFailureKind FailureKind { get; set; } = FalconFailureKind.Other;

        public void Failed(FalconConnectionException ex)
        {
            Failure = InstallHandlerSupport.Scrub(ex.Message) ?? "Falcon could not be reached.";
            FailureKind = ex.Kind;
        }
    }

    private static string LeadIn(FalconFailureKind kind) => kind switch
    {
        FalconFailureKind.Auth or FalconFailureKind.Permission => "CrowdStrike refused Kintsugi's API client:",
        FalconFailureKind.Server => "CrowdStrike is having a problem on its side:",
        _ => "Kintsugi cannot reach CrowdStrike:",
    };

    /// <summary>
    /// Counts the pass as one that reached Falcon or one that did not, and raises the alert once when three in a row did not. A pass
    /// that made no Falcon call changes nothing, except while a failure is open: then it asks Falcon for the customer id (never
    /// stored or logged), so a connection that came back is noticed and clears the error even with no install waiting.
    /// </summary>
    private async Task ReportConnectionAsync(FalconPass pass, List<string> problems, CancellationToken cancellationToken)
    {
        var settings = await _falconSettings.GetAsync(cancellationToken);
        if (settings is null || !settings.IsConfigured)
        {
            return;
        }

        if (!pass.Worked && pass.Failure is null && (settings.LastError is not null || settings.FailedPasses > 0) && _providers.FirstOrDefault(p => string.Equals(p.Id, FalconTag.Provider, StringComparison.OrdinalIgnoreCase)) is { } probe)
        {
            try
            {
                await probe.GetCustomerIdAsync(cancellationToken);
                pass.Worked = true;
            }
            catch (ExternalServiceException ex)
            {
                if (ex is FalconConnectionException connection)
                {
                    pass.Failed(connection);
                }
            }
        }

        if (pass.Failure is not null)
        {
            if (settings.RecordFailedPass())
            {
                var alerts = await _alertSettings.GetSettingsAsync(cancellationToken);
                if ((alerts?.CveAlertWebhookUrl ?? alerts?.SlackWebhookUrl) is { } webhook)
                {
                    var sentence = pass.Failure.TrimEnd();
                    sentence = sentence.EndsWith('.') ? sentence : sentence + ".";
                    try
                    {
                        await _chat.PostAsync(webhook, $"{LeadIn(pass.FailureKind)} {sentence} Security agent installs and Falcon tagging are paused until it works.", cancellationToken);
                        settings.MarkConnectionAlertSent();
                    }
                    catch (Exception ex) when (ex is ExternalServiceException or HttpRequestException)
                    {
                        problems.Add("The CrowdStrike connection alert could not be posted; it is tried again on the next pass.");
                    }
                }
            }
        }
        else if (pass.Worked)
        {
            settings.RecordGoodPass();
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);
    }

    private async Task<(int Cached, int Rejected)> CacheInstallersAsync(List<string> problems, FalconPass pass, CancellationToken cancellationToken)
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
                pass.Worked = true;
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
                if (ex is FalconConnectionException connection)
                {
                    pass.Failed(connection);
                }
            }

            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        return (cached, rejected);
    }

    private async Task<(int Verified, int TimedOut)> SettleJobsAsync(List<string> problems, FalconPass pass, CancellationToken cancellationToken)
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
                    var exists = await InstallHandlerSupport.ProviderFor(_providers, job.Provider).DeviceExistsAsync(deviceId, cancellationToken);
                    pass.Worked = true;
                    if (exists)
                    {
                        job.Verify(now);
                        verified++;
                        continue;
                    }
                }
                catch (ExternalServiceException ex)
                {
                    problems.Add($"Could not ask {job.Provider} whether a device is there: {ex.Message}");
                    if (ex is FalconConnectionException connection)
                    {
                        pass.Failed(connection);
                    }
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
