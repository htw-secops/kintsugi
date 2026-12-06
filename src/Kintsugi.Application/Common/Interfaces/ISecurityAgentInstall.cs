using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Common.Interfaces;

/// <param name="Platform">A <c>PlatformBucket</c> value (Windows, macOS, Linux).</param>
/// <param name="Architecture"><c>x64</c> or <c>arm64</c>.</param>
public record InstallerQuery(string Platform, string Architecture, string? DistroId, string? DistroVersion, string? PackageFormat, string Version);

/// <summary>An installer the vendor offers. <see cref="Sha256"/> is the hash the vendor's own API reported.</summary>
public record InstallerOffer(string Version, string Kind, string FileName, string Sha256, long SizeBytes);

/// <summary>
/// A security tool that Kintsugi can install. The job system only ever talks to this interface, so another tool is
/// one more implementation and one more registration; the jobs, the policy and the agents do not change.
/// </summary>
/// <remarks>Everything here is read-only against the vendor. Failures are <c>ExternalServiceException</c>, with no secret in the message.</remarks>
public interface ISecurityAgentInstallProvider
{
    public const long MaxInstallerBytes = 600L * 1024 * 1024;

    /// <summary>The provider id (<c>crowdstrike_falcon</c>), the same one the security agent report uses.</summary>
    string Id { get; }

    /// <summary>The installer for this device at the pinned version, or null when the vendor offers none for it.
    /// Throws when the version itself is unknown to the vendor.</summary>
    Task<InstallerOffer?> FindInstallerAsync(InstallerQuery query, CancellationToken cancellationToken);

    /// <summary>Opens the installer's bytes (never more than <see cref="MaxInstallerBytes"/>). The caller disposes the
    /// stream and checks the hash.</summary>
    Task<Stream> OpenInstallerAsync(string sha256, CancellationToken cancellationToken);

    /// <summary>The customer id (Falcon CID), read from the vendor each time and never stored or logged.</summary>
    Task<string> GetCustomerIdAsync(CancellationToken cancellationToken);

    /// <summary>Whether the vendor's host list holds this device id. Throws when the vendor cannot be asked.</summary>
    Task<bool> DeviceExistsAsync(string deviceId, CancellationToken cancellationToken);
}

public interface ISecurityAgentInstallRepository
{
    Task<SecurityAgentInstallPolicy?> GetPolicyAsync(CancellationToken cancellationToken);
    Task AddPolicyAsync(SecurityAgentInstallPolicy policy, CancellationToken cancellationToken);

    Task<SecurityAgentInstallJob?> GetJobAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Tracked, newest first.</summary>
    Task<IReadOnlyList<SecurityAgentInstallJob>> GetJobsForHostAsync(Guid hostId, CancellationToken cancellationToken);

    Task<IReadOnlyList<SecurityAgentInstallJob>> GetJobsAsync(SecurityInstallStatus status, CancellationToken cancellationToken);

    /// <summary>How many jobs went into <c>installing</c> since this time. What the hourly limit counts.</summary>
    Task<int> CountStartedSinceAsync(DateTimeOffset since, CancellationToken cancellationToken);

    Task AddJobAsync(SecurityAgentInstallJob job, CancellationToken cancellationToken);

    Task<SecurityAgentInstaller?> GetInstallerAsync(Guid id, CancellationToken cancellationToken);
    Task<SecurityAgentInstaller?> FindInstallerAsync(string provider, string sha256, CancellationToken cancellationToken);
    Task AddInstallerAsync(SecurityAgentInstaller installer, CancellationToken cancellationToken);

    /// <summary>Installers a queued job is waiting for and the server does not hold yet.</summary>
    Task<IReadOnlyList<SecurityAgentInstaller>> GetInstallersToCacheAsync(CancellationToken cancellationToken);
}
