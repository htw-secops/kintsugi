namespace Kintsugi.Domain.Entities;

/// <summary>
/// Frozen with the detections. Device reasons overlap. Application, OS and package counts
/// are installations, not title counts. Coverage concerns the managed population only.
/// </summary>
public sealed record KevCoverage
{
    public const string Version = "native-advisories-v3";
    public string AssessmentVersion { get; init; } = Version;
    public string? CatalogueVersion { get; init; }
    public DateTimeOffset CatalogueUtc { get; init; }
    public DateTimeOffset? AdvisoryUtc { get; init; }
    public int ManagedDevices { get; init; }
    public int AssessedDevices { get; init; }
    public int MissingInventoryDevices { get; init; }
    public int StaleDevices { get; init; }
    public int PendingDevices { get; init; }
    public int FailedDevices { get; init; }
    public int UnsupportedDevices { get; init; }
    public int Applications { get; init; }
    /// <summary>Inventory rows searched against the active CISA and NVD product lists,
    /// including earlier rows. A search alone cannot count as a version assessment.</summary>
    public int ScreenedApplications { get; init; }
    public int UnidentifiedApplications { get; init; }
    public int AssessedApplications { get; init; }
    public int AssessedApplicationsWithoutMapping { get; init; }
    /// <summary>Of the applications checked, how many had a known identity and no
    /// matching product rule in the current index. Absence is never a verified fix.</summary>
    public int ApplicationsWithoutRule { get; init; }
    public int OperatingSystems { get; init; }
    public int AssessedOperatingSystems { get; init; }
    public int HistoryCheckedWindowsBuilds { get; init; }
    public int Packages { get; init; }
    public int AssessedPackages { get; init; }
    public int ObservedPackages { get; init; }
    // These counts are disjoint from the current installation counts. A device is
    // counted here only when it has no current check on any of its registrations.
    public int LastKnownOnlyDevices { get; init; }
    public int LastKnownApplications { get; init; }
    public int LastKnownOperatingSystems { get; init; }
    public int LastKnownPackages { get; init; }
    public int UnmappedTitles { get; init; }
    public int SuggestedTitles { get; init; }
    public int ExcludedInstallations { get; init; }
    public int HeldFindings { get; init; }
    public int UncertainFindings { get; init; }
    public int UnresolvedAdvisories { get; init; }
    public int UnidentifiedHosts { get; init; }
    public bool Partial => AssessmentVersion != Version || ManagedDevices == 0 || ManagedDevices != AssessedDevices ||
        MissingInventoryDevices + StaleDevices + PendingDevices + FailedDevices + UnsupportedDevices > 0 ||
        UnidentifiedHosts + UnresolvedAdvisories + HeldFindings + UncertainFindings + UnmappedTitles + SuggestedTitles > 0 ||
        LastKnownOnlyDevices + LastKnownApplications + LastKnownOperatingSystems + LastKnownPackages +
            HistoryCheckedWindowsBuilds + ObservedPackages > 0 ||
        UnidentifiedApplications > 0 || ScreenedApplications != Applications ||
        AdvisoryUtc == null || OperatingSystems != AssessedOperatingSystems || Packages != AssessedPackages ||
        Applications != AssessedApplications + ExcludedInstallations;
}
