namespace Kintsugi.Application.Common.Interfaces;

/// <summary>
/// When each release of an operating system stops getting security fixes, from endoflife.date.
/// </summary>
/// <remarks>
/// endoflife.date is a community-kept list of the dates the vendors publish; the vendor's own page is the authority and this
/// is a copy of it, so the report names the source. One anonymous GET per product, no key. A product it could not get
/// (the site is down and nothing is cached) is left out of the answer: a caller must read that as "unknown", never as
/// "supported".
/// </remarks>
public interface IEndOfLifeCatalog
{
    /// <summary>The releases of each of <paramref name="products"/> (endoflife.date's product names, such as
    /// <c>ubuntu</c>), for the ones it could get.</summary>
    Task<EndOfLifeData> GetAsync(IReadOnlyCollection<string> products, CancellationToken cancellationToken);
}

/// <param name="Products">Keyed by product name. A product missing here could not be fetched.</param>
/// <param name="FetchedUtc">When the oldest of the answers was fetched; null when nothing was.</param>
public record EndOfLifeData(IReadOnlyDictionary<string, EndOfLifeProduct> Products, DateTimeOffset? FetchedUtc);

/// <param name="Label">The vendor's name for the product, such as "Ubuntu".</param>
public record EndOfLifeProduct(string Label, IReadOnlyList<EndOfLifeRelease> Releases);

/// <param name="Name">The release's id on endoflife.date, such as <c>24.04</c> or <c>11-24h2-w</c>.</param>
/// <param name="EndOfLifeFrom">The day security fixes stop; null when none is published.</param>
/// <param name="IsEol">endoflife.date's own flag, used when no date is published.</param>
public record EndOfLifeRelease(string Name, string Label, DateOnly? EndOfLifeFrom, bool IsEol);
