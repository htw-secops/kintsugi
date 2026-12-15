using Kintsugi.Domain.Common;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// One position reading from one host's agent (IP-1218). Kept for <see cref="LocationSettings.RetentionDays"/> and then
/// deleted by <c>HostLocationPruner</c>. A reading is identified by the host and the moment the agent took it, so a batch
/// the agent sends again after a timeout adds nothing. The validity rules live in <see cref="IsPlausible"/> because the
/// handler skips an implausible reading rather than refusing the batch.
/// </summary>
public class HostLocation : BaseEntity
{
    public const int MaxAccuracyMetres = 100_000;

    public Guid HostId { get; private set; }

    public DateTimeOffset CapturedUtc { get; private set; }

    public DateTimeOffset ReceivedUtc { get; private set; }

    public double Latitude { get; private set; }

    public double Longitude { get; private set; }

    public double AccuracyMetres { get; private set; }

    public LocationSource Source { get; private set; }

    public LocationTrigger Trigger { get; private set; }

    private HostLocation()
    {
    }

    public static bool IsPlausible(double latitude, double longitude, double accuracyMetres) =>
        latitude is >= -90 and <= 90
        && longitude is >= -180 and <= 180
        && accuracyMetres is >= 0 and <= MaxAccuracyMetres; // NaN fails every comparison above

    public static HostLocation Record(
        Guid hostId, DateTimeOffset capturedUtc, DateTimeOffset receivedUtc, double latitude, double longitude, double accuracyMetres,
        LocationSource source, LocationTrigger trigger) =>
        new()
        {
            HostId = hostId,
            CapturedUtc = capturedUtc,
            ReceivedUtc = receivedUtc,
            Latitude = latitude,
            Longitude = longitude,
            AccuracyMetres = accuracyMetres,
            Source = source,
            Trigger = trigger,
        };
}
