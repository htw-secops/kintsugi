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
/// (<c>POST /devices/entities/devices/tags/v1</c>). It sends that one tag and no other field, so it cannot touch any other
/// tag or host setting. The API client needs "Hosts: Write" for this, on top of the read scopes the rest of the Falcon
/// integration uses.
/// </summary>
/// <remarks>
/// The path and body were written from Falcon's documentation and the tests use synthetic answers: they are not
/// confirmed against a live tenant. Falcon answers an add or remove with a list of per-device errors; any error is
/// treated as a failure of the whole batch, which the caller retries (add and remove are idempotent).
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

    public async Task SetTagAsync(IReadOnlyCollection<string> deviceIds, bool add, CancellationToken cancellationToken)
    {
        var ids = deviceIds.Where(i => !string.IsNullOrWhiteSpace(i)).Distinct().ToList();
        if (ids.Count == 0)
        {
            return;
        }

        var root = await FalconApi.RootAsync(_settings, cancellationToken);
        var token = await FalconApi.TokenAsync(_http, _settings, root, cancellationToken);
        foreach (var batch in ids.Chunk(BatchSize))
        {
            var body = JsonSerializer.Serialize(new { action = add ? "add" : "remove", device_ids = batch, tags = new[] { FalconTag.Name } });
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(root, Path)) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var response = await _http.SendAsync(request, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    throw new ExternalServiceException(FalconApi.Describe(response.StatusCode, "Falcon refused the tag change: check the API client has the Hosts Write scope"));
                }

                using var doc = JsonDocument.Parse(await FalconApi.ReadBodyAsync(response, cancellationToken));
                if (doc.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
                {
                    throw new ExternalServiceException($"Falcon reported {errors.GetArrayLength()} error(s) changing the tag.");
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
    }
}
