using Kintsugi.Domain.Common;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// What one host's agent last found for one security agent provider. One row per (host, provider).
/// </summary>
/// <remarks>
/// Vendor-neutral on purpose: the provider is a plain id (<c>crowdstrike_falcon</c>), so a new tool is a new
/// value, not a new column. Anything vendor-specific goes in <see cref="DetailJson"/>, which nothing depends on.
/// The history of device ids is <see cref="HostSecurityAgentDeviceId"/>.
/// </remarks>
public class HostSecurityAgent : BaseEntity
{
    public const int MaxProviderLength = 40;
    public const int MaxVersionLength = 64;
    public const int MaxDeviceIdLength = 128;
    public const int MaxDetailLength = 2000;

    public Guid HostId { get; private set; }
    public string Provider { get; private set; } = default!;
    public SecurityAgentStatus Status { get; private set; }

    /// <summary>Why the status is not a plain answer: <c>access_denied</c>, <c>timeout</c>, <c>not_found</c>,
    /// <c>parse_error</c> or <c>unsupported_platform</c>.</summary>
    public string? StatusReason { get; private set; }
    public string? Version { get; private set; }

    /// <summary>The device's id inside the vendor's tool (Falcon: the AID). Never the tenant or customer id.</summary>
    public string? DeviceId { get; private set; }

    /// <summary>Null means unknown: only some platforms can say.</summary>
    public bool? CloudConnected { get; private set; }

    /// <summary>When the agent ran the check. Up to an hour older than the report, because agents cache it.</summary>
    public DateTimeOffset CheckedAtUtc { get; private set; }
    public string? DetailJson { get; private set; }
    public DateTimeOffset LastReportedUtc { get; private set; }

    /// <summary>Whether the device has its per-device install switch (<c>security-agent-install-enabled</c>), as its agent last
    /// reported it for the whole device. Null is an older agent that did not say.</summary>
    public bool? InstallEnabled { get; private set; }

    private HostSecurityAgent()
    {
    }

    public static HostSecurityAgent Create(Guid hostId, string provider, DateTimeOffset now)
    {
        if (hostId == Guid.Empty || string.IsNullOrWhiteSpace(provider))
        {
            throw new DomainException("A security agent report must name its host and provider.");
        }

        return new HostSecurityAgent { HostId = hostId, Provider = provider, LastReportedUtc = now };
    }

    public void Report(
        SecurityAgentStatus status, string? statusReason, string? version, string? deviceId,
        bool? cloudConnected, DateTimeOffset checkedAtUtc, string? detailJson, DateTimeOffset now, bool? installEnabled = null)
    {
        InstallEnabled = installEnabled;
        Status = status;
        StatusReason = statusReason;
        Version = version;
        DeviceId = deviceId;
        CloudConnected = cloudConnected;
        CheckedAtUtc = checkedAtUtc;
        DetailJson = detailJson;
        LastReportedUtc = now;
        MarkUpdated();
    }
}
