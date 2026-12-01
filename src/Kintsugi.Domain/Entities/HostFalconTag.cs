using Kintsugi.Domain.Common;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// What the tagging run knows about one host: since when it has been non-compliant (or compliant), and the Falcon
/// device id it tagged. One row per host. Kintsugi computes compliance live and keeps no history of it, so this is
/// where "non-compliant for longer than N days" comes from.
/// </summary>
/// <remarks>
/// <see cref="HostId"/> is deliberately not a foreign key: when a host is deleted, the run still has to find the
/// row and take the tag off <see cref="TaggedDeviceId"/> before it forgets it.
/// </remarks>
public class HostFalconTag : BaseEntity
{
    public const int MaxDeviceIdLength = 128;

    public Guid HostId { get; private set; }

    /// <summary>Set while the host is non-compliant, cleared the moment it is seen compliant.</summary>
    public DateTimeOffset? NonCompliantSinceUtc { get; private set; }

    /// <summary>Set while the host is compliant, cleared the moment it is seen non-compliant.</summary>
    public DateTimeOffset? CompliantSinceUtc { get; private set; }

    /// <summary>The device id that carries the tag now. Null means Kintsugi has not tagged this host.</summary>
    public string? TaggedDeviceId { get; private set; }
    public DateTimeOffset? TaggedUtc { get; private set; }

    private HostFalconTag()
    {
    }

    public static HostFalconTag Create(Guid hostId)
    {
        return hostId == Guid.Empty ? throw new DomainException("A tag record must name its host.") : new HostFalconTag { HostId = hostId };
    }

    /// <summary>Records one look at the host. Only the two clear verdicts change anything: a host that is due, stale or
    /// unjudged keeps whatever it had, so "unknown" never starts or resets a clock.</summary>
    public void Observe(bool nonCompliant, DateTimeOffset now)
    {
        if (nonCompliant)
        {
            NonCompliantSinceUtc ??= now;
            CompliantSinceUtc = null;
        }
        else
        {
            CompliantSinceUtc ??= now;
            NonCompliantSinceUtc = null;
        }

        MarkUpdated();
    }

    public void MarkTagged(string deviceId, DateTimeOffset now)
    {
        TaggedDeviceId = string.IsNullOrWhiteSpace(deviceId) || deviceId.Length > MaxDeviceIdLength ? throw new DomainException("A device id is required.") : deviceId;
        TaggedUtc = now;
        MarkUpdated();
    }

    public void MarkUntagged()
    {
        TaggedDeviceId = null;
        TaggedUtc = null;
        MarkUpdated();
    }
}
