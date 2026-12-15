using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Location;

/// <summary>
/// A host's effective location setting, as its agent is told it (the <c>location</c> object of the check-in answer and of the
/// <c>POST /api/host-location</c> answer). Mirrored by the Windows agent (IP-1219) as <c>enabled</c> / <c>intervalMinutes</c>.
/// </summary>
public record HostLocationPolicyDto(bool Enabled, int IntervalMinutes);

/// <summary>What an administrator sees and edits fleet-wide. Retention is how long readings are kept.</summary>
public record LocationSettingsDto(bool Enabled, int IntervalMinutes, int RetentionDays)
{
    public static LocationSettingsDto From(LocationSettings settings) =>
        new(settings.Enabled, settings.IntervalMinutes, settings.RetentionDays);
}

/// <summary>One reading, as the admin map and a host's history draw it. Source and trigger are the camelCase wire words.</summary>
public record HostLocationDto(DateTimeOffset CapturedUtc, double Latitude, double Longitude, double AccuracyMetres, string Source, string Trigger)
{
    public static HostLocationDto From(HostLocation reading) =>
        new(reading.CapturedUtc, reading.Latitude, reading.Longitude, reading.AccuracyMetres,
            HostLocationWire.ToWire(reading.Source), HostLocationWire.ToWire(reading.Trigger));
}

/// <summary>One map pin: a host's newest reading and how its last attempt went. <c>Person</c> is the short name or the last
/// signed-in user, never the full name; the UI falls back to the host name.</summary>
public record LatestHostLocationDto(
    Guid HostId,
    string HostName,
    string? Person,
    DateTimeOffset CapturedUtc,
    DateTimeOffset ReceivedUtc,
    double Latitude,
    double Longitude,
    double AccuracyMetres,
    string Source,
    string Trigger,
    string? Status,
    string? StatusDetail,
    DateTimeOffset? StatusUtc);

/// <summary>Everything the host details panel shows about location: the override, what is in force, the last reading and the
/// agent's status.</summary>
public record HostLocationSummaryDto(
    bool? EnabledOverride,
    int? IntervalMinutesOverride,
    HostLocationPolicyDto Effective,
    string? Status,
    string? StatusDetail,
    DateTimeOffset? StatusUtc,
    HostLocationDto? LastReading);
