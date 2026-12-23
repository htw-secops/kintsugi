using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.FalconTagging;
using Kintsugi.Application.SecurityAgents;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Coverage;

/// <summary>
/// The matches both the Hosts list and <c>GetCoverageQuery</c> need (IP-1320), worked out once from rows the caller has already
/// read, so the column on the Hosts page and the number on the Autonomy page cannot disagree. Pure. See "Coverage: CrowdStrike
/// and Snipe-IT against Kintsugi" in src/CLAUDE.md.
/// </summary>
public sealed class CoverageContext
{
    private readonly ISecurityAgentExpectations _expectations;
    private readonly ILookup<Guid, HostSecurityAgent> _agents;
    private readonly ILookup<string, SnipeItAssetSnapshot> _snipeIndex;
    private readonly DateTimeOffset _now;

    private CoverageContext(
        ISecurityAgentExpectations expectations, ILookup<Guid, HostSecurityAgent> agents, FalconMatch match,
        ILookup<string, SnipeItAssetSnapshot> snipeIndex, IReadOnlyList<FalconDevice> devices, IReadOnlyList<SnipeItAssetSnapshot> snipeRows,
        bool crowdStrikeAvailable, DateTimeOffset? crowdStrikePulledUtc, DateTimeOffset now)
    {
        _expectations = expectations;
        _agents = agents;
        Match = match;
        _snipeIndex = snipeIndex;
        Devices = devices;
        SnipeRows = snipeRows;
        CrowdStrikeAvailable = crowdStrikeAvailable;
        CrowdStrikePulledUtc = crowdStrikePulledUtc;
        SnipePulledUtc = snipeRows.Count == 0 ? null : snipeRows.Max(r => r.PulledUtc);
        _now = now;
    }

    public FalconMatch Match { get; }
    public IReadOnlyList<FalconDevice> Devices { get; }
    public IReadOnlyList<SnipeItAssetSnapshot> SnipeRows { get; }

    /// <summary>Whether CrowdStrike's own view can be trusted (see <see cref="CrowdStrikeStatus.ViewAvailable"/>).</summary>
    public bool CrowdStrikeAvailable { get; }

    public DateTimeOffset? CrowdStrikePulledUtc { get; }

    /// <summary>When Snipe-IT was last read; null when no snapshot exists yet.</summary>
    public DateTimeOffset? SnipePulledUtc { get; }

    public static CoverageContext Build(
        IReadOnlyList<Host> hosts, IReadOnlyList<HostSecurityAgent> agents, IReadOnlyList<HostSecurityAgentDeviceId> aidHistory,
        IReadOnlyList<FalconDevice> devices, FalconSettings? falconSettings, IReadOnlyList<SnipeItAssetSnapshot> snipeRows,
        ISecurityAgentExpectations expectations, DateTimeOffset now) =>
        new(
            expectations, agents.ToLookup(a => a.HostId), FalconMatch.Build(hosts, agents, aidHistory, devices), SnipeMatch.Index(snipeRows),
            devices, snipeRows, CrowdStrikeStatus.ViewAvailable(falconSettings, now), falconSettings?.LastSuccessUtc, now);

    /// <summary>The Hosts page's CrowdStrike word for a host; null when Falcon is not expected on its platform.</summary>
    public CrowdStrikeVerdict? CrowdStrikeFor(Host host)
    {
        var expected = _expectations.ExpectedFor(PlatformBucket.From(host.OperatingSystem));
        var falconExpected = expected.Any(p => string.Equals(p, FalconTag.Provider, StringComparison.OrdinalIgnoreCase));
        if (!falconExpected)
        {
            return null;
        }

        var rows = _agents[host.Id].ToList();
        var deviceView = SecurityAgentCoverage.Of([FalconTag.Provider], rows)?.State;
        var version = rows.FirstOrDefault(r => string.Equals(r.Provider, FalconTag.Provider, StringComparison.OrdinalIgnoreCase))?.Version;
        return CrowdStrikeStatus.Of(true, deviceView, version, Match.DeviceFor(host), CrowdStrikeAvailable, host.LastSeenUtc, _now);
    }

    public SnipeMatchResult SnipeFor(Host host) => SnipeMatch.Of(host.SerialNumber, _snipeIndex);
}
