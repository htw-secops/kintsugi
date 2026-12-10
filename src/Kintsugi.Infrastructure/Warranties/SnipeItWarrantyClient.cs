using System.Globalization;
using System.Text.Json;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Infrastructure.SnipeIt;

namespace Kintsugi.Infrastructure.Warranties;

/// <summary>
/// Reads every asset's <c>warranty_expires</c> from Snipe-IT, the fallback for hosts no manufacturer dated (see
/// <c>WarrantySettings</c>). Snipe computes that field as <c>purchase_date + warranty_months</c>; it is not stored, so
/// an asset missing either has none.
/// </summary>
/// <remarks>
/// Paged 500 at a time and cross-checked against the reported <c>total</c>, the lesson gwtools' <c>snipe_client</c>
/// learned: a short read does not look like an error, it looks like a fleet with no warranties. Snipe also answers
/// some errors with HTTP 200 and <c>{"status":"error"}</c>, so a page without <c>rows</c> is a failure too.
/// </remarks>
public class SnipeItWarrantyClient : ISnipeItWarrantyClient
{
    private readonly SnipeItClient _snipe;

    /// <summary>Reads through <see cref="SnipeItClient"/>, so the warranty lookup shares the asset sync's paging, its
    /// short-read check and its request pace (IP-1136). An unpaced client is for tests only.</summary>
    public SnipeItWarrantyClient(HttpClient http, SnipeItPacer? pacer = null)
    {
        _snipe = new SnipeItClient(http, pacer ?? new SnipeItPacer(TimeProvider.System, (_, _) => Task.CompletedTask));
    }

    public async Task<IReadOnlyDictionary<string, DateTimeOffset>> ListWarrantiesAsync(string baseUrl, string token, CancellationToken cancellationToken)
    {
        var warranties = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var asset in await _snipe.ListRowsAsync(new SnipeItConnection(baseUrl, token), "hardware", cancellationToken))
        {
            if (SnipeItClient.Text(asset, "serial") is { Length: > 0 } serial && ExpiryOf(asset) is { } expires)
            {
                var key = serial.Trim().ToUpperInvariant();
                if (!warranties.TryGetValue(key, out var known) || expires > known)
                {
                    warranties[key] = expires;
                }
            }
        }

        return warranties;
    }

    /// <summary>Snipe sends a date as <c>{"date": "2026-09-19", "formatted": "19/09/2026"}</c> on most endpoints and as a
    /// bare string on others; only the ISO part is read, never the locale-formatted one.</summary>
    public static DateTimeOffset? ExpiryOf(JsonElement asset)
    {
        if (!asset.TryGetProperty("warranty_expires", out var value))
        {
            return null;
        }

        var text = value.ValueKind switch
        {
            JsonValueKind.Object when value.TryGetProperty("date", out var d) && d.ValueKind == JsonValueKind.String => d.GetString(),
            JsonValueKind.String => value.GetString(),
            _ => null,
        };

        return text is { Length: >= 10 }
            && DateTimeOffset.TryParseExact(text[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
                ? date
                : null;
    }
}
