namespace Kintsugi.Application.Vanta;

/// <summary>
/// One record in Vanta's <c>VulnerableComponent</c> resource — a system component that
/// vulnerabilities are reported against. Kintsugi maps one of these to each managed host.
/// </summary>
/// <remarks>
/// Field names and their required-ness come straight from
/// <c>PUT /v1/resources/vulnerable_component</c> in
/// https://developer.vanta.com/reference/build-integrations.json. Every property here is required by
/// that schema, which is why none of them is nullable: a record that cannot be filled honestly is
/// not built at all (see <see cref="VantaResourceBuilder"/>, which drops a host that has never
/// checked in rather than inventing a <see cref="CollectedTimestamp"/> for it).
/// </remarks>
public record VantaVulnerableComponent(
    string DisplayName,
    string UniqueId,
    string ExternalUrl,
    DateTimeOffset CollectedTimestamp,
    string Name,
    string Description,
    string TargetType);

/// <summary>
/// One record in Vanta's <c>PackageVulnerabilityConnectors</c> resource — a vulnerable package on a
/// component. Kintsugi maps one of these to each out-of-date application, and one per host to a
/// pending operating-system update.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="VulnerableComponentUniqueId"/> must equal the <see cref="VantaVulnerableComponent.UniqueId"/>
/// of a component Vanta already holds, which is why the two syncs are ordered and why a failed
/// component sync cancels the package sync outright — see <c>SyncVantaResourcesCommandHandler</c>.
/// </para>
/// <para>
/// <see cref="CveId"/>, <see cref="Cvss3Score"/> and <see cref="Cvss3Vector"/> are set only on a record
/// for a known-exploited (CISA KEV) CVE that NVD's version ranges matched to a confirmed application
/// mapping, and the score and vector only when the CVE has a CVSS 3 one. A record for an out-of-date
/// version leaves all three null: that comparison has no CVE feed behind it, so any value there would be
/// a guess presented as a finding. <c>isReachable</c> stays absent altogether, since there is no
/// reachability analysis. See <see cref="Domain.Entities.VantaSettings.Severity"/> for the same reasoning
/// applied to the one such field Vanta makes mandatory.
/// </para>
/// </remarks>
public record VantaPackageVulnerability(
    string DisplayName,
    string UniqueId,
    string ExternalUrl,
    string PackageName,
    string PackageVersion,
    double Severity,
    string VulnerableComponentUniqueId,
    string Description,
    bool IsResolvable,
    string RemediationInstructions,
    string? CveId = null,
    double? Cvss3Score = null,
    string? Cvss3Vector = null);

/// <summary>
/// The complete state of the world this server would send Vanta right now: every component, and
/// every package vulnerability across all of them.
/// </summary>
/// <remarks>
/// Deliberately one object holding both halves, built in full before anything is sent. Each Vanta
/// sync endpoint is a state-of-the-world replacement — anything previously sent and now omitted is
/// deleted on Vanta's side — so there is no such thing as a partial or chunked upload here, and a
/// builder that streamed would be a builder that could delete half the inventory on an exception
/// halfway through.
/// </remarks>
public record VantaFleetSnapshot(
    IReadOnlyList<VantaVulnerableComponent> Components,
    IReadOnlyList<VantaPackageVulnerability> Packages);

/// <summary>
/// One known-exploited (CISA KEV) CVE matched to one application installed on one host: the input the
/// builder turns into a CVE record. The join from match to host is the handler's, so the builder stays pure.
/// </summary>
/// <param name="CvssVersion">"3.0" or "3.1" make the score and vector Vanta's <c>cvss3</c> fields; any other
/// revision is not sent, because the fields are named for CVSS 3.</param>
/// <param name="UpdateAvailable">Kintsugi's verdict for that installation; null is unknown.</param>
public record VantaExploitedApplication(
    string SerialNumber,
    string Hostname,
    string ApplicationName,
    string Version,
    string CveId,
    double? CvssScore,
    string? CvssVector,
    string? CvssVersion,
    DateTimeOffset? KevDueDateUtc,
    bool? UpdateAvailable);
