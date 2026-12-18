namespace Kintsugi.Application.Common.Interfaces;

/// <summary>
/// Queries OSV.dev for the vulnerabilities affecting distribution packages.
/// </summary>
/// <remarks>
/// <para>
/// <b>This exists because NVD cannot answer the question for a Linux package.</b> Distributions
/// backport security fixes without changing the upstream version, so matching a dpkg version
/// against NVD's CPE ranges reports CVEs the distribution fixed months ago. OSV carries the
/// distributions' own advisories and is therefore backport-aware: verified against the live API,
/// Ubuntu 22.04's <c>openssl</c> answers 48 vulnerabilities at <c>3.0.2-0ubuntu1.15</c> and 36 at
/// <c>3.0.2-0ubuntu1.19</c> — the same upstream 3.0.2 either way. Do not route packages through
/// <c>INvdClient</c>.
/// </para>
/// <para>
/// <b>Query by name and ecosystem, never by purl.</b> Both forms are documented and only one
/// works everywhere: <c>pkg:rpm/rocky/openssl@3.0.7-27.el9</c> answers nothing while
/// <c>{name: openssl, ecosystem: "Rocky Linux:9"}</c> answers ten.
/// </para>
/// <para>
/// <b>And the name is the source package.</b> <c>libssl3</c> answers 0 on Ubuntu 22.04 where its
/// source package <c>openssl</c> answers 48; <c>libc6</c> answers 0 where <c>glibc</c> answers
/// 38. The agents report source names for this reason — see <c>InstalledPackage.Name</c>.
/// </para>
/// </remarks>
public interface IOsvClient
{
    /// <summary>
    /// Asks about many packages at once, returning the OSV identifiers affecting each.
    /// </summary>
    /// <remarks>
    /// One HTTP call per batch, with follow-ups only for results that carry a page token.
    /// OSV publishes no API key and no rate limit, but the caller still bounds itself per
    /// run — see <c>VulnerabilitySettings.PackagesPerRun</c> —
    /// because a first run against a whole fleet should not be one enormous request either.
    ///
    /// A query whose ecosystem OSV does not recognize fails the <em>whole batch</em> with a 400,
    /// so an implementation must not mix ecosystems it has not validated; the caller batches per
    /// ecosystem for that reason.
    /// </remarks>
    Task<IReadOnlyList<OsvQueryResult>> QueryBatchAsync(
        IReadOnlyList<OsvPackageQuery> queries, CancellationToken cancellationToken);

    /// <summary>
    /// One OSV record's CVE identifiers, CVSS vector and available per-CVE package evidence.
    /// </summary>
    /// <remarks>
    /// A batch hit naming its own CVE needs no further lookup to establish a match. A broader
    /// notice can also mention CVEs fixed earlier or affecting other packages. For those we
    /// can read the distribution's individual CVE record by ID, without sending package data.
    /// The persistent ID and score cache cannot answer that package-specific question.
    ///
    /// Reads OSV's <c>upstream</c> and <c>aliases</c> both: every record checked carried its CVEs
    /// in <c>upstream</c> and none in <c>aliases</c>, but <c>aliases</c> is the older and more
    /// widely populated field and other ecosystems use it.
    ///
    /// The vector is the other half of why this fetch is worth making. OSV publishes no base
    /// score — the distributions' advisories carry a vector and leave the number to NVD — so
    /// without it a CVE found only through a Linux package would stay unscored forever. See
    /// <c>CvssVector</c>, which turns the vector into the score.
    /// </remarks>
    Task<OsvAdvisoryRecord> GetAdvisoryAsync(string osvId, CancellationToken cancellationToken);
}

/// <param name="CvssVector">The first CVSS v3.x vector the record carries, or null. OSV can list
/// several severity entries — including its own distribution-specific bands like Ubuntu's
/// "low"/"high", which are not CVSS and are ignored.</param>
/// <param name="PackageEvidence">The scope of a single distribution CVE. Only retained for
/// this run and evaluated separately for every source package, release and version.</param>
public record OsvAdvisoryRecord(
    IReadOnlyList<string> CveIds, string? CvssVector, DateTimeOffset? ModifiedUtc = null,
    IOsvPackageEvidence? PackageEvidence = null);

public interface IOsvPackageEvidence
{
    OsvApplicability Evaluate(OsvPackageQuery query);
}

/// <summary>OutsideScope excludes only this CVE from a notice. An incomplete or unsupported
/// record cannot exclude a CVE or establish a new match.</summary>
public enum OsvApplicability { Unknown, Affected, OutsideScope }

public record OsvPackageQuery(string Ecosystem, string Name, string Version);

/// <param name="OsvIds">An empty list is a clean answer only when Error is null.</param>
/// <param name="ModifiedUtcById">OSV's revision times for validating cached advisory records.</param>
/// <param name="Error">An incomplete result keeps the last matches for this package. Other
/// positions in the batch can still have complete results.</param>
public record OsvQueryResult(
    OsvPackageQuery Query, IReadOnlyList<string> OsvIds,
    IReadOnlyDictionary<string, DateTimeOffset>? ModifiedUtcById = null, string? Error = null);
