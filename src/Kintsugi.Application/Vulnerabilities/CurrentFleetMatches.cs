using Kintsugi.Domain.Entities;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.Vulnerabilities;

/// <summary>Use the same committed CISA generation on the impact screen and in vendor alerts.
/// Other exploit intelligence cannot supply a CISA match when that generation is missing.</summary>
internal sealed record CurrentFleetMatches(ILookup<string, string> Sources, bool Complete)
{
    public static async Task<CurrentFleetMatches> ReadAsync(IReadOnlyList<KevAlertRow> rows,
        IVulnerabilityRepository vulnerabilities, IKevExposureRepository exposures, TimeProvider time,
        CancellationToken cancellationToken)
    {
        var cisa = rows.Where(r => r.IsCisa).Select(r => r.CveId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var other = rows.Where(r => !r.IsCisa).Select(r => r.CveId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found = new List<FleetCveSource>();
        if (other.Count > 0)
            found.AddRange((await vulnerabilities.GetFleetCveSourcesAsync(other.ToList(), cancellationToken))
                .Where(m => other.Contains(m.CveId) && !cisa.Contains(m.CveId)));

        var reading = await exposures.ReadAsync(cancellationToken);
        var current = reading?.IsCurrent(time.GetUtcNow()) == true;
        if (current)
        {
            foreach (var match in reading!.Managed().Where(f => cisa.Contains(f.Cve)))
            {
                foreach (var product in match.Products ?? [])
                    found.Add(new(match.Cve, KevProductEvidence.IsPackageSource(product.Source) ? "package" :
                        product.OperatingSystem ? "operating_system" : "application"));
            }
        }
        return new(found.Distinct().OrderBy(m => m.Source, StringComparer.Ordinal)
            .ToLookup(m => m.CveId, m => m.Source, StringComparer.OrdinalIgnoreCase),
            current && reading?.Refresh.Coverage is { Partial: false });
    }
}
