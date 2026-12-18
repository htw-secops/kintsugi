using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Infrastructure.EndOfLife;

/// <inheritdoc cref="IEndOfLifeCatalog" />
/// <remarks>
/// A singleton with its own memory, so a report does not call out each time: a product is asked for again after a day. A
/// failed fetch keeps what is held, however old, and only a product never fetched is left out, because an old date is
/// better than none and a missing one must not read as supported. Nothing is stored in the database, so a restart asks
/// again. The address is fixed, not a setting, like CISA's: who says when a system is out of support is not a thing to point
/// elsewhere.
/// </remarks>
public sealed class EndOfLifeCatalog : IEndOfLifeCatalog
{
    public const string ClientName = "endoflife";
    public const string BaseUrl = "https://endoflife.date/api/v1/products/";
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);

    private static readonly Regex ProductName = new("^[a-z0-9-]+$", RegexOptions.Compiled);

    private readonly IHttpClientFactory _clients;
    private readonly ILogger<EndOfLifeCatalog> _logger;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, (EndOfLifeProduct Product, DateTimeOffset FetchedUtc)> _cache = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    public EndOfLifeCatalog(IHttpClientFactory clients, ILogger<EndOfLifeCatalog> logger, TimeProvider? clock = null)
    {
        _clients = clients;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<EndOfLifeData> GetAsync(IReadOnlyCollection<string> products, CancellationToken cancellationToken)
    {
        // One caller at a time, so two reports opened together make one fetch of each product.
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var now = _clock.GetUtcNow();
            var stale = products.Where(p => !_cache.TryGetValue(p, out var held) || now - held.FetchedUtc >= MaxAge).Distinct().ToList();
            await Task.WhenAll(stale.Select(p => RefreshAsync(p, now, cancellationToken)));

            var answer = new Dictionary<string, EndOfLifeProduct>();
            DateTimeOffset? oldest = null;
            foreach (var p in products.Distinct())
            {
                if (_cache.TryGetValue(p, out var held))
                {
                    answer[p] = held.Product;
                    oldest = oldest is null || held.FetchedUtc < oldest ? held.FetchedUtc : oldest;
                }
            }

            return new EndOfLifeData(answer, oldest);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RefreshAsync(string product, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!ProductName.IsMatch(product))
        {
            return;
        }

        try
        {
            using var response = await _clients.CreateClient(ClientName).GetAsync(BaseUrl + product, cancellationToken);
            response.EnsureSuccessStatusCode();
            var parsed = Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (parsed is not null)
            {
                _cache[product] = (parsed, now);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not read end-of-life dates for {Product}; keeping {Held}.", product, _cache.ContainsKey(product) ? "the copy held" : "nothing");
        }
    }

    /// <summary>Reads endoflife.date's <c>/api/v1/products/{name}</c>. Null when the answer holds no releases.</summary>
    public static EndOfLifeProduct? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("result", out var result) || !result.TryGetProperty("releases", out var releases) || releases.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var list = new List<EndOfLifeRelease>();
        foreach (var r in releases.EnumerateArray())
        {
            var name = r.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var label = r.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString()! : name;
            DateOnly? eol = r.TryGetProperty("eolFrom", out var e) && e.ValueKind == JsonValueKind.String
                && DateOnly.TryParseExact(e.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
            var isEol = r.TryGetProperty("isEol", out var i) && i.ValueKind == JsonValueKind.True;
            list.Add(new EndOfLifeRelease(name, label, eol, isEol));
        }

        if (list.Count == 0)
        {
            return null;
        }

        var productLabel = result.TryGetProperty("label", out var pl) && pl.ValueKind == JsonValueKind.String ? pl.GetString()! : "";
        return new EndOfLifeProduct(productLabel, list);
    }
}
