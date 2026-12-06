using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;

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
    private const int PageSize = 500;

    private readonly HttpClient _http;

    public SnipeItWarrantyClient(HttpClient http)
    {
        _http = http;
    }

    public async Task<IReadOnlyDictionary<string, DateTimeOffset>> ListWarrantiesAsync(string baseUrl, string token, CancellationToken cancellationToken)
    {
        var api = baseUrl.TrimEnd('/');
        api = api.EndsWith("/api/v1", StringComparison.OrdinalIgnoreCase) ? api : api + "/api/v1";

        var warranties = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        int seen = 0, total;
        do
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{api}/hardware?limit={PageSize}&offset={seen}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            JsonElement page;
            try
            {
                using var response = await _http.SendAsync(request, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    throw new ExternalServiceException($"Snipe-IT refused the asset list ({(int)response.StatusCode}).");
                }

                page = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException)
            {
                throw new ExternalServiceException($"Snipe-IT could not be read: {ex.Message}", ex);
            }

            if (!page.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array
                || !page.TryGetProperty("total", out var totalElement) || !totalElement.TryGetInt32(out total))
            {
                var message = page.TryGetProperty("messages", out var m) ? m.ToString() : "no rows";
                throw new ExternalServiceException($"Snipe-IT did not return an asset list ({message}).");
            }

            if (rows.GetArrayLength() == 0 && seen < total)
            {
                throw new ExternalServiceException($"Snipe-IT's asset list stopped at {seen} of {total}.");
            }

            foreach (var asset in rows.EnumerateArray())
            {
                seen++;
                if (Text(asset, "serial") is { Length: > 0 } serial && ExpiryOf(asset) is { } expires)
                {
                    var key = serial.Trim().ToUpperInvariant();
                    if (!warranties.TryGetValue(key, out var known) || expires > known)
                    {
                        warranties[key] = expires;
                    }
                }
            }
        }
        while (seen < total);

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

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
