using Kintsugi.Domain.Common;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// One host's attempt to get a missing security agent installed. The row is the audit record: it is never deleted, and
/// it holds the device, the provider, the pinned version and how it ended. It never holds a customer id or token.
/// </summary>
/// <remarks>
/// A failed install is retried at most twice more (three attempts in all), after a delay, then it stops and is
/// flagged for IT. Nothing is ever uninstalled or repaired automatically: removing a protected sensor can need a
/// maintenance token, so a failure is left for a person.
/// </remarks>
public class SecurityAgentInstallJob : BaseEntity
{
    public const int MaxAttempts = 3;
    public const int MaxReasonLength = 40;
    public const int MaxErrorLength = 1000;

    /// <summary>Reasons an agent may report, and the few the server sets itself. Nothing else is stored.</summary>
    public static readonly IReadOnlySet<string> AgentReasons = new HashSet<string>
    {
        "unsupported_os", "unsupported_architecture", "unsupported_distro", "unsupported_kernel", "low_disk",
        "conflicting_agent", "mdm_profile_missing", "hash_mismatch", "signature_invalid", "download_failed", "install_failed", "installer_timeout",
    };

    /// <summary>Failures worth another try: the install itself did not work, not "this device cannot take it".</summary>
    public static readonly IReadOnlySet<string> RetryableReasons = new HashSet<string> { "download_failed", "install_failed", "installer_timeout" };

    private static readonly TimeSpan[] RetryDelays = [TimeSpan.FromHours(1), TimeSpan.FromHours(4)];

    public Guid HostId { get; private set; }
    public string Provider { get; private set; } = default!;
    public string Platform { get; private set; } = default!;
    public string Version { get; private set; } = default!;
    public SecurityInstallStatus Status { get; private set; }
    public string? Reason { get; private set; }
    public string? Error { get; private set; }
    public int Attempts { get; private set; }

    /// <summary>True when a person has to look: the job ended in a way retrying cannot fix.</summary>
    public bool FlaggedForIt { get; private set; }
    public DateTimeOffset NotBeforeUtc { get; private set; }
    public DateTimeOffset? LastStartedUtc { get; private set; }
    public DateTimeOffset? InstalledUtc { get; private set; }
    public DateTimeOffset? VerifiedUtc { get; private set; }
    public bool RestartRequired { get; private set; }
    public Guid? InstallerId { get; private set; }

    /// <summary>Why this one job may run although the policy's <c>InstallsEnabled</c> is off, and at the version it names rather
    /// than the policy's pin: the CrowdStrike repair route (IP-1342) took Falcon off this PC for a repair install and this puts
    /// it back. Null for every other job, which the kill switch still stops.</summary>
    public string? BypassReason { get; private set; }

    private SecurityAgentInstallJob()
    {
    }

    public static SecurityAgentInstallJob Create(Guid hostId, string provider, string platform, string version, DateTimeOffset now)
    {
        if (hostId == Guid.Empty || string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(version))
        {
            throw new DomainException("An install job needs a host, a provider and a version.");
        }

        return new SecurityAgentInstallJob
        {
            HostId = hostId, Provider = provider, Platform = platform, Version = version, Status = SecurityInstallStatus.Queued, NotBeforeUtc = now,
        };
    }

    /// <summary>The job that puts Falcon back after a repair route removed it. It ignores the policy's kill switch and pin (see
    /// <see cref="BypassReason"/>) and nothing else: servers, maintenance and removed hosts still stop it.</summary>
    public static SecurityAgentInstallJob ForRepairRoute(Guid hostId, string provider, string platform, string version, Guid routeId, DateTimeOffset now)
    {
        var job = Create(hostId, provider, platform, version, now);
        job.BypassReason = $"CrowdStrike repair route {routeId:D}: Falcon was removed from this PC for a repair install, so it goes back although installs are off.";
        return job;
    }

    /// <summary>A record that the agent was found stopped, degraded or unknown, so nothing was installed over it.</summary>
    public static SecurityAgentInstallJob Skipped(Guid hostId, string provider, string platform, string version, string reason, DateTimeOffset now)
    {
        var job = Create(hostId, provider, platform, version, now);
        job.Status = SecurityInstallStatus.PrechecksFailed;
        job.Reason = reason;
        job.FlaggedForIt = true;
        return job;
    }

    public bool IsActive => Status is SecurityInstallStatus.Queued or SecurityInstallStatus.Installing or SecurityInstallStatus.Installed;

    public void AssignInstaller(Guid installerId)
    {
        InstallerId = installerId;
        MarkUpdated();
    }

    public void Start(DateTimeOffset now)
    {
        if (Status != SecurityInstallStatus.Queued)
        {
            throw new DomainException("Only a queued install can start.");
        }

        Status = SecurityInstallStatus.Installing;
        Attempts++;
        LastStartedUtc = now;
        Reason = null;
        Error = null;
        MarkUpdated();
    }

    /// <summary>The vendor could not be asked for this job. It stays queued (the next cycle asks again) and keeps the words, so the
    /// reason is visible where the install is. The text holds no secret: the caller scrubs it.</summary>
    public void NoteVendorError(string error)
    {
        Error = Text(error);
        MarkUpdated();
    }

    public void PrechecksFailed(string reason, string? error)
    {
        Status = SecurityInstallStatus.PrechecksFailed;
        Reason = Word(reason);
        Error = Text(error);
        FlaggedForIt = true;
        MarkUpdated();
    }

    public void Installed(bool restartRequired, DateTimeOffset now)
    {
        Status = SecurityInstallStatus.Installed;
        InstalledUtc = now;
        RestartRequired = restartRequired;
        Reason = null;
        Error = null;
        MarkUpdated();
    }

    /// <summary>The attempt failed. Goes back in the queue after a delay when the reason is worth retrying and attempts
    /// are left; otherwise it stops and is flagged.</summary>
    public void Fail(string reason, string? error, DateTimeOffset now)
    {
        Reason = Word(reason);
        Error = Text(error);
        if (RetryableReasons.Contains(Reason) && Attempts < MaxAttempts)
        {
            Status = SecurityInstallStatus.Queued;
            NotBeforeUtc = now + RetryDelays[Math.Clamp(Attempts - 1, 0, RetryDelays.Length - 1)];
        }
        else
        {
            Status = SecurityInstallStatus.Failed;
            FlaggedForIt = true;
        }

        MarkUpdated();
    }

    /// <summary>A person has looked: the job stops blocking, so the next report from the host can queue a new one.</summary>
    public void ClearFlag()
    {
        FlaggedForIt = false;
        MarkUpdated();
    }

    public void Verify(DateTimeOffset now)
    {
        Status = SecurityInstallStatus.Verified;
        VerifiedUtc = now;
        FlaggedForIt = false;
        MarkUpdated();
    }

    private static string Word(string? reason) =>
        string.IsNullOrWhiteSpace(reason) ? "install_failed" : (reason.Length > MaxReasonLength ? reason[..MaxReasonLength] : reason);

    private static string? Text(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : (text.Length > MaxErrorLength ? text[..MaxErrorLength] : text);
}
