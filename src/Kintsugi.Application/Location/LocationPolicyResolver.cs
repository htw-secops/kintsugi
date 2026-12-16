using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Location;

/// <summary>
/// The location setting in force for one host: its own override, else the fleet's. The one place the rule lives, used by the
/// check-in answer, the location report and the admin views, so they cannot disagree. Pure, so it is tested without a database.
/// </summary>
public static class LocationPolicyResolver
{
    public static HostLocationPolicyDto For(Host host, LocationSettings? settings) =>
        For(host.LocationEnabledOverride, host.LocationIntervalMinutesOverride, settings ?? LocationSettings.Defaults());

    public static HostLocationPolicyDto For(bool? enabledOverride, int? intervalOverride, LocationSettings settings) =>
        new(enabledOverride ?? settings.Enabled, intervalOverride ?? settings.IntervalMinutes);
}
