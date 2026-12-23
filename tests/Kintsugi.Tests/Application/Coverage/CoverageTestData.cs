using Kintsugi.Application.FalconTagging;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Application.Coverage;

/// <summary>Made-up hosts, devices and assets for the Coverage tests (IP-1320). The repo is public: no real serial, AID, name or address.</summary>
internal static class CoverageTestData
{
    public static readonly DateTimeOffset Now = new(2026, 12, 22, 0, 0, 0, TimeSpan.Zero);

    public static Host AHost(string name, string serial, string os = "Windows 11 Pro", bool server = false)
    {
        var host = new Host(name, serial, os, "192.0.2.10");
        host.RecordHeartbeat(HostStatus.Online);
        if (server)
        {
            host.RecordRole(true);
        }

        return host;
    }

    public static FalconDevice ADevice(
        string aid, string? hostname = null, string? serial = null, DateTimeOffset? lastSeen = null, string platform = "Windows",
        string productType = "Workstation", string containment = "normal", bool reduced = false) =>
        FalconDevice.Create(aid, hostname, serial, platform, productType, lastSeen?.AddDays(-30), lastSeen ?? Now, containment, reduced, "7.18.1");

    public static HostSecurityAgent Falcon(Guid hostId, string? aid, SecurityAgentStatus status = SecurityAgentStatus.Ok, string version = "7.18")
    {
        var row = HostSecurityAgent.Create(hostId, FalconTag.Provider, Now);
        row.Report(status, null, version, aid, null, Now, null, Now);
        return row;
    }

    public static HostSecurityAgentDeviceId History(Guid hostId, string aid) => HostSecurityAgentDeviceId.Create(hostId, FalconTag.Provider, aid, Now);

    public static SnipeItAssetSnapshot AnAsset(
        int id, string? serial, string statusType = "deployable", bool archived = false, bool checkedOut = false, int? category = 12) =>
        SnipeItAssetSnapshot.Create(id, serial, "TAG-" + id, "Model " + id, "Status " + statusType, statusType, archived, category, checkedOut, Now);
}

/// <summary>A clock the test sets: the Coverage windows (7 days, 14 days, 26 hours) are tested at their edges.</summary>
internal sealed class SettableTime(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public void Advance(TimeSpan by) => Now += by;
    public override DateTimeOffset GetUtcNow() => Now;
}
