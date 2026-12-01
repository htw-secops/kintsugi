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
                if (!response.IsSuccessStatusCode)
                {
                    throw new ExternalServiceException(FalconApi.Describe(response.StatusCode, "Falcon refused the tag change: check the API client has the Hosts Write scope"));
                }

                using var doc = JsonDocument.Parse(await FalconApi.ReadBodyAsync(response, cancellationToken));
                if (doc.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
                {
                    var named = errors.EnumerateArray()
                        .Select(e => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null)
                        .Where(id => id is not null).Select(id => id!).ToHashSet();
                    var changed = doc.RootElement.TryGetProperty("resources", out var resources) && resources.ValueKind == JsonValueKind.Array
                        ? resources.EnumerateArray()
                            .Where(r => r.ValueKind == JsonValueKind.Object && r.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                                && !(r.TryGetProperty("updated", out var updated) && updated.ValueKind == JsonValueKind.False))
                            .Select(r => r.GetProperty("id").GetString()!).ToHashSet()
                        : [];
                    if (named.Count == 0 && changed.Count == 0)
                    {
                        throw new ExternalServiceException($"Falcon reported {errors.GetArrayLength()} error(s) changing the tag and did not say for which devices.");
                    }

                    failed.UnionWith(batch.Where(id => named.Contains(id) || !changed.Contains(id)));
                }
            }
            catch (HttpRequestException ex)
            {
                throw new ExternalServiceException($"Falcon could not be reached ({ex.HttpRequestError}).");
            }
            catch (JsonException)
            {
                throw new ExternalServiceException("Falcon answered with something that is not the expected JSON.");
            }
        }

        return failed;
    }
}
