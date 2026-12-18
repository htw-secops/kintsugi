namespace Kintsugi.Domain.Entities;

/// <summary>
/// Frozen with the detections. Device reasons overlap. Application, OS and package counts
/// are installations, not title counts. Coverage concerns the managed population only.
/// </summary>
public sealed record KevCoverage
{
    public const string Version = "native-advisories-v2";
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
    public int AssessedApplications { get; init; }
    public int OperatingSystems { get; init; }
    public int AssessedOperatingSystems { get; init; }
    public int Packages { get; init; }
    public int AssessedPackages { get; init; }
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
        AdvisoryUtc == null || OperatingSystems != AssessedOperatingSystems || Packages != AssessedPackages ||
        Applications != AssessedApplications + ExcludedInstallations;
}
