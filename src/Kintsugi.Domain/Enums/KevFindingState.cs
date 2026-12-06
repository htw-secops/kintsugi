namespace Kintsugi.Domain.Enums;

/// <summary>What the server concluded about one open known-exploited finding from a vulnerability source.</summary>
public enum KevFindingState
{
    /// <summary>On the device's current record at the source. Counts for priority and for the mismatch check.</summary>
    Open,

    /// <summary>On an old record of the device (it was reinstalled and got a new id). Reported, never counted against the device.</summary>
    StaleDuplicate,

    /// <summary>No Kintsugi device matched by device id, serial number or hostname. Reported, never acted on.</summary>
    Unmatched,
}
