namespace Kintsugi.Domain.Entities;

/// <summary>One link out of an NVD record that helps an administrator fix or contain the CVE: its https URL and NVD's
/// own tags for it (<c>Mitigation</c>, <c>Vendor Advisory</c>, <c>Patch</c>). Held as JSON on <see cref="Vulnerability"/>.</summary>
public record NvdReference(string Url, List<string> Tags);
