using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.FalconTagging;
using Kintsugi.Infrastructure.SecurityAgentInstall;

namespace Kintsugi.Infrastructure.FalconTagging;

/// <summary>
/// Adds or removes <see cref="FalconTag.Name"/> on devices through Falcon's Hosts API
/// (<c>PATCH /devices/entities/devices/tags/v1</c>). It sends that one tag and no other field, so it cannot touch any other
/// tag or host setting. The API client needs "Hosts: Write" for this, on top of the read scopes the rest of the Falcon
/// integration uses.
/// </summary>
/// <remarks>
/// The path and body were written from Falcon's documentation and the tests use synthetic answers: they are not
/// confirmed against a live tenant. Falcon answers an add or remove with <c>resources</c> (one entry per device it changed) and a
/// list of <c>errors</c>. A device is failed when an error names it (<c>id</c>) or, with errors present, when it is missing from
/// <c>resources</c>; the failed ids go back to the caller, which retries only those (add and remove are idempotent). Errors
/// with no <c>resources</c> and no ids cannot be matched to devices, so they fail the whole batch.
/// </remarks>
public class FalconHostTagger : IFalconHostTagger
{
    public const int BatchSize = 500;
    private const string Path = "/devices/entities/devices/tags/v1";

    private readonly HttpClient _http;
    private readonly IFalconSettingsRepository _settings;

    public FalconHostTagger(HttpClient http, IFalconSettingsRepository settings)
    {
        _http = http;
        _settings = settings;
    }

    public async Task<IReadOnlySet<string>> SetTagAsync(IReadOnlyCollection<string> deviceIds, bool add, CancellationToken cancellationToken)
    {
        var failed = new HashSet<string>();
        var ids = deviceIds.Where(i => !string.IsNullOrWhiteSpace(i)).Distinct().ToList();
        if (ids.Count == 0)
        {
            return failed;
        }

        var root = await FalconApi.RootAsync(_settings, cancellationToken);
        var token = await FalconApi.TokenAsync(_http, _settings, root, cancellationToken);
        foreach (var batch in ids.Chunk(BatchSize))
        {
            var body = JsonSerializer.Serialize(new { action = add ? "add" : "remove", device_ids = batch, tags = new[] { FalconTag.Name } });
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Patch, new Uri(root, Path)) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var response = await _http.SendAsync(request, cancellationToken);

                // A tag that is not on a device, or a device Falcon no longer has, is already removed: the batch is
                // "not found", and holding the row for a retry would keep a deleted host's row for ever.
                if (!add && response.StatusCode == HttpStatusCode.NotFound)
                {
                    await FalconApi.ConnectedAsync(_settings, cancellationToken);
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw await FalconApi.FailureAsync(_settings, response, "Falcon refused the tag change: check the API client has the Hosts Write scope", cancellationToken);
                }

                using var doc = JsonDocument.Parse(await FalconApi.ReadBodyAsync(response, cancellationToken));
                await FalconApi.ConnectedAsync(_settings, cancellationToken);
                failed.UnionWith(FailedIn(doc.RootElement, batch, add));
            }
            catch (HttpRequestException ex)
            {
                throw await FalconApi.UnreachableAsync(_settings, ex, cancellationToken);
            }
            catch (JsonException)
            {
                throw await FalconApi.NotJsonAsync(_settings, cancellationToken);
            }
        }

        return failed;
    }

    /// <summary>
    /// Which devices of <paramref name="batch"/> Falcon did not change. UpdateDeviceTags answers <c>resources[]</c> with
    /// <c>{device_id, updated, code, error}</c> per device, and <c>errors[]</c> for the call as a whole, so a device is
    /// changed only when it is listed with <c>updated</c> not false and no error, even when <c>errors</c> is empty. An
    /// entry with no device id says nothing about any device and is skipped, never failing the batch. When removing, a
    /// 404 for a device is "already removed". An answer that lists nothing and reports no error is taken as done.
    /// </summary>
    internal static IEnumerable<string> FailedIn(JsonElement answer, IEnumerable<string> batch, bool add)
    {
        var changed = new HashSet<string>();
        var refused = new HashSet<string>();
        var anyEntry = false;

        if (answer.TryGetProperty("resources", out var resources) && resources.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in resources.EnumerateArray())
            {
                anyEntry = true;
                if (Text(entry, "device_id") is not { } id)
                {
                    continue;
                }

                var notFound = !add && Code(entry) == 404;
                var failedEntry = (entry.TryGetProperty("updated", out var updated) && updated.ValueKind == JsonValueKind.False)
                    || HasError(entry) || Code(entry) >= 400;
                (failedEntry && !notFound ? refused : changed).Add(id);
            }
        }

        if (answer.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
        {
            foreach (var error in errors.EnumerateArray())
            {
                anyEntry = true;
                if ((Text(error, "id") ?? Text(error, "device_id")) is { } id && !(!add && Code(error) == 404))
                {
                    refused.Add(id);
                }
            }
        }

        return anyEntry ? batch.Where(id => refused.Contains(id) || !changed.Contains(id) && !NotFoundOnRemove(answer, id, add)) : [];
    }

    // A device named only by a 404 error while removing is removed, whether or not it is also listed in resources.
    private static bool NotFoundOnRemove(JsonElement answer, string id, bool add) =>
        !add && answer.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array
        && errors.EnumerateArray().Any(e => (Text(e, "id") ?? Text(e, "device_id")) == id && Code(e) == 404);

    private static string? Text(JsonElement entry, string name) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
            ? v.GetString() : null;

    private static int? Code(JsonElement entry) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("code", out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var code) ? code : null;

    private static bool HasError(JsonElement entry) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("error", out var e)
        && e.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
        && !(e.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(e.GetString()))
        && !(e.ValueKind == JsonValueKind.Object && !e.EnumerateObject().Any());
}
