using Kintsugi.Application.Coverage;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Hosts;

/// <summary>Whose a device is (IP-1343): a PC someone uses, IT stock, or not known.</summary>
public enum FleetMembership
{
    /// <summary>Checked out to a person in Snipe-IT, or a server (Snipe-IT does not hold servers).</summary>
    InUse,

    /// <summary>In stock and ready to be issued: Snipe-IT's status type is deployable and the asset is not checked out.</summary>
    StockReady,

    /// <summary>In stock and waiting for a wipe or disposal: status type pending, archived or undeployable, not checked out.</summary>
    StockRetiring,

    /// <summary>No Snipe-IT snapshot yet, or the host is not in Snipe-IT, or is in it twice.</summary>
    Unknown,
}

/// <summary>
/// The one rule that tells IT stock from users' PCs (IP-1343), pure. It reads Snipe-IT's status <i>type</i>
/// (<c>deployable</c>, <c>pending</c>, <c>archived</c>, <c>undeployable</c>), never the label text, which is the
/// administrator's to name. See "Fleet hygiene" in src/CLAUDE.md.
/// </summary>
public static class FleetMembershipRules
{
    public static FleetMembership Of(Host host, SnipeMatchResult? snipe)
    {
        if (host.Role != HostRole.EndUserDevice)
        {
            return FleetMembership.InUse;
        }

        if (snipe is not { State: SnipeMatch.Matched, Asset: { } asset })
        {
            return FleetMembership.Unknown;
        }

        if (asset.CheckedOut)
        {
            return FleetMembership.InUse;
        }

        if (asset.Archived || asset.StatusType is "pending" or "archived" or "undeployable")
        {
            return FleetMembership.StockRetiring;
        }

        return asset.StatusType == "deployable" ? FleetMembership.StockReady : FleetMembership.Unknown;
    }

    /// <summary>Each host's membership from the snapshot rows. Empty rows (no sync yet) leave every host <see cref="FleetMembership.Unknown"/>
    /// (a server is still in use).</summary>
    public static Dictionary<Guid, FleetMembership> Map(IReadOnlyList<Host> hosts, IReadOnlyList<SnipeItAssetSnapshot> snipeRows)
    {
        var index = SnipeMatch.Index(snipeRows);
        return hosts.ToDictionary(h => h.Id, h => Of(h, SnipeMatch.Of(h.SerialNumber, index)));
    }

    /// <summary>The wire word (<c>inUse</c>, <c>stockReady</c>, <c>stockRetiring</c>, <c>unknown</c>) read by <c>host_mapper.dart</c>.</summary>
    public static string Word(FleetMembership m) => m switch
    {
        FleetMembership.InUse => "inUse",
        FleetMembership.StockReady => "stockReady",
        FleetMembership.StockRetiring => "stockRetiring",
        _ => "unknown",
    };
}
