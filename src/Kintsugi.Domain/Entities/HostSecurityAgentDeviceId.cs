using Kintsugi.Domain.Common;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// Every device id a security agent has reported for one host, with when it was first and last seen. A
/// reinstall gives the agent a new id, and the vendor's tool keeps the old record: two ids for one provider on
/// one host is how those duplicates are found.
/// </summary>
public class HostSecurityAgentDeviceId : BaseEntity
{
    public Guid HostId { get; private set; }
    public string Provider { get; private set; } = default!;
    public string DeviceId { get; private set; } = default!;
    public DateTimeOffset FirstSeenUtc { get; private set; }
    public DateTimeOffset LastSeenUtc { get; private set; }

    private HostSecurityAgentDeviceId()
    {
    }

    public static HostSecurityAgentDeviceId Create(Guid hostId, string provider, string deviceId, DateTimeOffset now) =>
        new() { HostId = hostId, Provider = provider, DeviceId = deviceId, FirstSeenUtc = now, LastSeenUtc = now };

    public void Seen(DateTimeOffset now)
    {
        LastSeenUtc = now;
        MarkUpdated();
    }
}
