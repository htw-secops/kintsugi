using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Infrastructure.SnipeIt;

/// <summary>
/// Keeps every Snipe-IT request this process makes to about <see cref="RequestsPerMinute"/> a minute, and waits out a
/// 429. A singleton, so the warranty lookup and the asset sync share one budget.
/// </summary>
/// <remarks>
/// The Snipe this was built for sits behind a rate limit that bans an address for exceeding 200 requests a minute, and this server's
/// egress address may be shared with other clients of it; 85 leaves room for them. The NinjaOne script this replaces
/// slept 10 to 60 minutes on a 429 because a thousand PCs shared one bucket; one server paced like this rarely sees one.
/// </remarks>
public sealed class SnipeItPacer
{
    public const int RequestsPerMinute = 85;

    /// <summary>The longest a 429's <c>Retry-After</c> is honoured for.</summary>
    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(75);

    /// <summary>What a 429 without <c>Retry-After</c> waits.</summary>
    public static readonly TimeSpan DefaultRetryAfter = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1) / RequestsPerMinute;

    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset _next = DateTimeOffset.MinValue;

    public SnipeItPacer()
        : this(TimeProvider.System, (wait, token) => Task.Delay(wait, token))
    {
    }

    /// <summary>For tests: a clock and a delay that need not really wait.</summary>
    public SnipeItPacer(TimeProvider time, Func<TimeSpan, CancellationToken, Task> delay)
    {
        _time = time;
        _delay = delay;
    }

    /// <summary>Returns when the next request may start.</summary>
    public async Task WaitTurnAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var now = _time.GetUtcNow();
            if (_next > now)
            {
                await _delay(_next - now, cancellationToken);
                now = _next;
            }

            _next = now + Interval;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task SleepAsync(TimeSpan wait, CancellationToken cancellationToken) => _delay(wait, cancellationToken);

    /// <summary>Holds every caller's next request back by <paramref name="wait"/> from now: a 429 is Snipe saying this
    /// address is over its limit, so the warranty lookup must back off with the sync rather than keep sending into the
    /// ban. Never brings the next slot forward.</summary>
    public async Task DeferAsync(TimeSpan wait, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var until = _time.GetUtcNow() + wait;
            if (until > _next)
            {
                _next = until;
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>
/// Snipe-IT's REST API, for the asset sync (<c>SyncSnipeItAssetsCommandHandler</c>), the settings page's pickers and the
/// warranty lookup's fallback (<c>SnipeItWarrantyClient</c>, which reads through <see cref="ListRowsAsync"/>).
/// </summary>
/// <remarks>
/// <para><b>Paged and cross-checked against <c>total</c></b>, the lesson gwtools' <c>snipe_client</c> learned: a short read
/// does not look like an error, it looks like assets that do not exist. Snipe also answers some errors with HTTP 200 and
/// <c>{"status":"error"}</c>, so a page without <c>rows</c>, or a write without <c>status: success</c>, is a failure.</para>
/// <para><b>Every string is html-unescaped</b> (<see cref="WebUtility.HtmlDecode"/>, Python's <c>html.unescape</c>): Snipe's
/// API returns <c>&amp;#039;</c> for an apostrophe, which would otherwise read as a change on every run.</para>
/// <para><b>Retries:</b> a 429 is waited out (its <c>Retry-After</c>, capped at <see cref="SnipeItPacer.MaxRetryAfter"/>)
/// for reads and writes, through <see cref="SnipeItPacer.DeferAsync"/> so every caller in the process waits with it; a
/// transport failure is retried for reads only, since a write may have landed.</para>
/// <para><b>The token goes on each request</b>, never on <c>DefaultRequestHeaders</c>: a typed client outlives one call
/// (the rule the GitHub and Vanta clients follow). No error message carries it.</para>
/// </remarks>
public class SnipeItClient : ISnipeItClient
{
    public const int PageSize = 500;
    public const int MaxAttempts = 4;

    private readonly HttpClient _http;
    private readonly SnipeItPacer _pacer;

    public SnipeItClient(HttpClient http, SnipeItPacer pacer)
    {
        _http = http;
        _pacer = pacer;
    }

    public async Task<IReadOnlyList<SnipeItAsset>> ListAssetsAsync(SnipeItConnection connection, CancellationToken cancellationToken) =>
        (await ListRowsAsync(connection, "hardware", cancellationToken)).Select(ReadAsset).OfType<SnipeItAsset>().ToList();

    public async Task<IReadOnlyList<SnipeItAsset>> ListArchivedAssetsAsync(SnipeItConnection connection, CancellationToken cancellationToken) =>
        (await ListRowsAsync(connection, "hardware?status=Archived", cancellationToken)).Select(ReadAsset).OfType<SnipeItAsset>().ToList();

    public async Task<IReadOnlyList<SnipeItItem>> ListAsync(SnipeItConnection connection, SnipeItList list, CancellationToken cancellationToken)
    {
        var path = list switch
        {
            SnipeItList.Models => "models",
            SnipeItList.Manufacturers => "manufacturers",
            SnipeItList.StatusLabels => "statuslabels",
            SnipeItList.Categories => "categories",
            SnipeItList.Fieldsets => "fieldsets",
            SnipeItList.Locations => "locations",
            _ => throw new ArgumentOutOfRangeException(nameof(list)),
        };
        return (await ListRowsAsync(connection, path, cancellationToken))
            .Select(row => Int(row, "id") is { } id && Text(row, "name") is { } name ? new SnipeItItem(id, name) : null)
            .OfType<SnipeItItem>()
            .ToList();
    }

    public async Task<IReadOnlyList<SnipeItField>> ListFieldsAsync(SnipeItConnection connection, CancellationToken cancellationToken) =>
        (await ListRowsAsync(connection, "fields", cancellationToken))
            .Select(row => Int(row, "id") is { } id && Text(row, "name") is { } name && Text(row, "db_column_name") is { } column
                ? new SnipeItField(id, name, column)
                : null)
            .OfType<SnipeItField>()
            .ToList();

    public async Task<SnipeItAsset> GetAssetAsync(SnipeItConnection connection, int id, CancellationToken cancellationToken)
    {
        var body = await SendAsync(connection, HttpMethod.Get, $"hardware/{id}", null, isRead: true, cancellationToken);
        return ReadAsset(body) ?? throw new ExternalServiceException($"Snipe-IT did not return asset {id}.");
    }

    public async Task UpdateAssetAsync(
        SnipeItConnection connection, int id, IReadOnlyDictionary<string, object> values, CancellationToken cancellationToken) =>
        Payload(await SendAsync(connection, HttpMethod.Patch, $"hardware/{id}", values, isRead: false, cancellationToken), $"update asset {id}");

    public async Task<int> CreateAssetAsync(
        SnipeItConnection connection, IReadOnlyDictionary<string, object> values, CancellationToken cancellationToken) =>
        IdOf(Payload(await SendAsync(connection, HttpMethod.Post, "hardware", values, isRead: false, cancellationToken), "create an asset"));

    public async Task<int> CreateManufacturerAsync(SnipeItConnection connection, string name, CancellationToken cancellationToken) =>
        IdOf(Payload(await SendAsync(connection, HttpMethod.Post, "manufacturers", new Dictionary<string, object> { ["name"] = name },
            isRead: false, cancellationToken), $"create manufacturer '{name}'"));

    public async Task<int> CreateModelAsync(
        SnipeItConnection connection, string name, int categoryId, int manufacturerId, int fieldsetId, CancellationToken cancellationToken,
        string? modelNumber = null)
    {
        var body = new Dictionary<string, object>
        {
            ["name"] = name,
            ["category_id"] = categoryId,
            ["manufacturer_id"] = manufacturerId,
            ["fieldset_id"] = fieldsetId,
        };
        if (!string.IsNullOrWhiteSpace(modelNumber))
        {
            body["model_number"] = modelNumber;
        }

        return IdOf(Payload(await SendAsync(connection, HttpMethod.Post, "models", body, isRead: false, cancellationToken), $"create model '{name}'"));
    }

    public async Task CheckoutToLocationAsync(SnipeItConnection connection, int assetId, int locationId, CancellationToken cancellationToken) =>
        Payload(await SendAsync(connection, HttpMethod.Post, $"hardware/{assetId}/checkout", new Dictionary<string, object>
        {
            ["checkout_to_type"] = "location",
            ["assigned_location"] = locationId,
        }, isRead: false, cancellationToken), $"check asset {assetId} out to location {locationId}");

    /// <summary>Every row of a list endpoint, paged <see cref="PageSize"/> at a time; throws on a short read.</summary>
    public async Task<IReadOnlyList<JsonElement>> ListRowsAsync(SnipeItConnection connection, string path, CancellationToken cancellationToken)
    {
        var all = new List<JsonElement>();
        int total;
        do
        {
            var page = await SendAsync(connection, HttpMethod.Get, $"{path}{(path.Contains('?') ? '&' : '?')}limit={PageSize}&offset={all.Count}", null, isRead: true, cancellationToken);
            if (!page.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array
                || !page.TryGetProperty("total", out var totalElement) || !totalElement.TryGetInt32(out total))
            {
                throw new ExternalServiceException($"Snipe-IT did not return a {path} list ({Messages(page) ?? "no rows"}).");
            }

            if (rows.GetArrayLength() == 0 && all.Count < total)
            {
                throw new ExternalServiceException($"Snipe-IT's {path} list stopped at {all.Count} of {total}.");
            }

            all.AddRange(rows.EnumerateArray().Select(r => r.Clone()));
        }
        while (all.Count < total);

        return all;
    }

    private async Task<JsonElement> SendAsync(
        SnipeItConnection connection, HttpMethod method, string path, IReadOnlyDictionary<string, object>? body, bool isRead,
        CancellationToken cancellationToken)
    {
        var url = Api(connection.BaseUrl) + "/" + path;
        for (var attempt = 1; ; attempt++)
        {
            await _pacer.WaitTurnAsync(cancellationToken);
            using var request = new HttpRequestMessage(method, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.Token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (body is not null)
            {
                request.Content = JsonContent.Create(body);
            }

            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, cancellationToken);
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
            {
                // A read is safe to repeat. A write may have landed before the connection dropped, so it is not.
                if (isRead && attempt < MaxAttempts)
                {
                    await _pacer.SleepAsync(TimeSpan.FromSeconds(5 * attempt), cancellationToken);
                    continue;
                }

                throw new ExternalServiceException($"Snipe-IT could not be reached ({ex.GetType().Name}).", ex);
            }

            using (response)
            {
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    if (attempt < MaxAttempts)
                    {
                        // Moves the shared pacer's next slot, so the retry below and every other caller wait it out.
                        await _pacer.DeferAsync(RetryAfter(response), cancellationToken);
                        continue;
                    }

                    throw new ExternalServiceException($"Snipe-IT kept answering 429 Too Many Requests ({MaxAttempts} tries).");
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw new ExternalServiceException($"Snipe-IT refused {method} {path.Split('?')[0]} ({(int)response.StatusCode}).");
                }

                try
                {
                    return await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
                }
                catch (JsonException ex)
                {
                    throw new ExternalServiceException($"Snipe-IT's answer to {method} {path.Split('?')[0]} was not JSON.", ex);
                }
            }
        }
    }

    /// <summary><c>Retry-After</c> as seconds or a date, capped; the default when absent.</summary>
    public static TimeSpan RetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        var wait = header?.Delta ?? (header?.Date is { } date ? date - DateTimeOffset.UtcNow : SnipeItPacer.DefaultRetryAfter);
        return wait < TimeSpan.Zero ? TimeSpan.Zero : wait > SnipeItPacer.MaxRetryAfter ? SnipeItPacer.MaxRetryAfter : wait;
    }

    public static string Api(string baseUrl)
    {
        var api = baseUrl.Trim().TrimEnd('/');
        return api.EndsWith("/api/v1", StringComparison.OrdinalIgnoreCase) ? api : api + "/api/v1";
    }

    /// <summary>A write's <c>payload</c>, or a failure carrying Snipe's own messages.</summary>
    private static JsonElement Payload(JsonElement answer, string what)
    {
        if (answer.ValueKind == JsonValueKind.Object && Text(answer, "status") == "success")
        {
            return answer.TryGetProperty("payload", out var payload) ? payload : default;
        }

        var messages = Messages(answer) ?? "no reason given";
        throw new ExternalServiceException($"Snipe-IT would not {what}: {(messages.Length > 300 ? messages[..300] : messages)}");
    }

    private static int IdOf(JsonElement payload) =>
        payload.ValueKind == JsonValueKind.Object && Int(payload, "id") is { } id
            ? id
            : throw new ExternalServiceException("Snipe-IT reported success but returned no id.");

    private static string? Messages(JsonElement answer) =>
        answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("messages", out var m) ? WebUtility.HtmlDecode(m.ToString()) : null;

    /// <summary>One asset, its custom fields keyed by <c>db_column_name</c>. Snipe keys them by label, and sends an empty
    /// array rather than an object when there are none.</summary>
    public static SnipeItAsset? ReadAsset(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object || Int(row, "id") is not { } id)
        {
            return null;
        }

        var fields = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (row.TryGetProperty("custom_fields", out var custom) && custom.ValueKind == JsonValueKind.Object)
        {
            foreach (var field in custom.EnumerateObject())
            {
                if (field.Value.ValueKind == JsonValueKind.Object && Text(field.Value, "field") is { } column)
                {
                    fields[column] = Text(field.Value, "value");
                }
            }
        }

        JsonElement? model = Object(row, "model");
        SnipeItAssignment? assigned = Object(row, "assigned_to") is { } a && Text(a, "type") is { } type && Int(a, "id") is { } assignedId
            ? new SnipeItAssignment(type, assignedId, Text(a, "name"))
            : null;
        return new SnipeItAsset(
            id,
            Text(row, "serial"),
            Text(row, "name"),
            Text(row, "asset_tag"),
            model is { } mm ? Int(mm, "id") : null,
            model is { } mn ? Text(mn, "name") : null,
            fields,
            Object(row, "category") is { } c ? Int(c, "id") : null,
            Object(row, "rtd_location") is { } r ? Int(r, "id") : null,
            assigned,
            Object(row, "status_label") is { } s ? Text(s, "name") : null,
            Object(row, "status_label") is { } t ? Text(t, "status_type") ?? Text(t, "status_meta") : null);
    }

    private static JsonElement? Object(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : null;

    /// <summary>A string, html-unescaped; a number as its invariant text; null for anything else.</summary>
    public static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => WebUtility.HtmlDecode(value.GetString()),
                JsonValueKind.Number => value.GetRawText(),
                _ => null,
            }
            : null;

    private static int? Int(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.Number when value.TryGetInt32(out var n) => n,
                JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var s) => s,
                _ => null,
            }
            : null;
}
