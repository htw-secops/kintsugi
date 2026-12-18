using System.Text.Json;

namespace Kintsugi.Domain.Entities;

/// <summary>Admin-only diagnostics for the most recent assessment. Resolve host identities
/// on read. These are never detections, patch authorisations or integration feed rows.</summary>
public sealed record KevCoverageGap(Guid HostId, string[] Reasons, string[] CandidateCves, string[] Examples,
    KevStoredChecks? StoredChecks = null);

/// <summary>Current advisories evaluated against earlier inventory. Candidate CVEs
/// here are separate from confirmed detections and from the previous detection ledger.</summary>
public sealed record KevStoredChecks(int Applications, int OperatingSystems, int Packages, string[] CandidateCves);

public sealed class KevCoverageReview
{
    public int Id { get; private set; } = 1;
    public DateTimeOffset SyncedAtUtc { get; private set; }
    public string GapsJson { get; private set; } = "[]";

    public void Record(DateTimeOffset at, IReadOnlyList<KevCoverageGap> gaps)
    {
        SyncedAtUtc = at;
        GapsJson = JsonSerializer.Serialize(gaps);
    }

    public IReadOnlyList<KevCoverageGap> Gaps() =>
        JsonSerializer.Deserialize<KevCoverageGap[]>(GapsJson) ?? throw new JsonException("Missing KEV coverage evidence.");
}
