using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Infrastructure.SecurityAgentInstall;

namespace Kintsugi.Infrastructure.FalconDevices;

/// <summary>
/// Reads CrowdStrike's whole device list through the Hosts API (IP-1320): ids from
/// <c>GET /devices/queries/devices-scroll/v1?limit=5000</c>, following <c>meta.pagination.offset</c> until a page returns no
/// ids, then details from <c>POST /devices/entities/devices/v2</c> in batches of 500. Read-only: the API client needs
/// "Hosts: Read" and nothing else. Token and error handling are <see cref="FalconApi"/>'s.
/// </summary>
/// <remarks>
/// **A short read throws.** The ids read are compared with <c>meta.pagination.total</c> from the first page, and the details
/// returned with the ids asked for; either mismatch is an <see cref="ExternalServiceException"/>, as <c>SnipeItClient</c>
/// does, because a partial list would look like devices CrowdStrike does not have. No message carries the token.
/// Not confirmed against a live tenant: written from CrowdStrike's API documentation, and the tests use synthetic answers.
/// </remarks>
public class FalconDeviceSource : IFalconDeviceSource
{
    public const int PageSize = 5000;
    /// <summary>Batches of 500, not the API's 1,000: a full device record runs a few KB, and <c>FalconApi.ReadBodyAsync</c> refuses an
    /// answer over 8 MB, which a batch of 1,000 could approach.</summary>
    public const int DetailBatch = 500;
    private const int MaxPages = 200;

    private readonly HttpClient _http;
    private readonly IFalconSettingsRepository _settings;

    public FalconDeviceSource(HttpClient http, IFalconSettingsRepository settings)
    {
        _http = http;
        _settings = settings;
    }

    public async Task<IReadOnlyList<FalconDeviceInfo>> ListAsync(CancellationToken cancellationToken)
    {
        var root = await FalconApi.RootAsync(_settings, cancellationToken);
        var token = await FalconApi.TokenAsync(_http, _settings, root, cancellationToken);
        try
        {
            var ids = new List<string>();
            long? total = null;
            string? offset = null;
            for (var page = 0; page < MaxPages; page++)
            {
                var path = $"/devices/queries/devices-scroll/v1?limit={PageSize}" + (offset is null ? string.Empty : $"&offset={Uri.EscapeDataString(offset)}");
                using var doc = await SendAsync(new HttpRequestMessage(HttpMethod.Get, new Uri(root, path)), token, cancellationToken);
                var answer = doc.RootElement;
                var pagination = answer.TryGetProperty("meta", out var meta) && meta.TryGetProperty("pagination", out var p) ? p : default;
                if (page == 0 && pagination.ValueKind == JsonValueKind.Object && pagination.TryGetProperty("total", out var t) && t.TryGetInt64(out var n))
                {
                    total = n;
                }

                var before = ids.Count;
                if (answer.TryGetProperty("resources", out var resources) && resources.ValueKind == JsonValueKind.Array)
                {
                    ids.AddRange(resources.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!));
                }

                offset = pagination.ValueKind == JsonValueKind.Object && pagination.TryGetProperty("offset", out var o) && o.ValueKind == JsonValueKind.String
                    ? o.GetString() : null;
                if (ids.Count == before || string.IsNullOrEmpty(offset))
                {
                    break;
                }
            }

            var distinct = ids.Where(i => !string.IsNullOrWhiteSpace(i)).Distinct(StringComparer.Ordinal).ToList();
            if (total is { } expected && distinct.Count != expected)
            {
                throw new ExternalServiceException($"Falcon listed {distinct.Count} device ids but reported {expected}: the list is incomplete, so nothing was read.");
            }

            var devices = new List<FalconDeviceInfo>(distinct.Count);
            foreach (var batch in distinct.Chunk(DetailBatch))
            {
                var body = JsonSerializer.Serialize(new { ids = batch });
                using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(root, "/devices/entities/devices/v2"))
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                };
                using var doc = await SendAsync(request, token, cancellationToken);
                var read = doc.RootElement.TryGetProperty("resources", out var resources) && resources.ValueKind == JsonValueKind.Array
                    ? resources.EnumerateArray().Select(Parse).OfType<FalconDeviceInfo>().ToList() : [];
                if (read.Select(d => d.DeviceId).Distinct(StringComparer.Ordinal).Count() != batch.Length)
                {
                    throw new ExternalServiceException($"Falcon returned details for {read.Count} of {batch.Length} devices asked for, so nothing was read.");
                }

                devices.AddRange(read);
            }

            return devices;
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

    private async Task<JsonDocument> SendAsync(HttpRequestMessage request, string token, CancellationToken cancellationToken)
    {
        using (request)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await _http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new ExternalServiceException(FalconApi.Describe(response.StatusCode, "Falcon refused the device list: check the API client has the Hosts Read scope"));
            }

            return JsonDocument.Parse(await FalconApi.ReadBodyAsync(response, cancellationToken));
        }
    }

    internal static FalconDeviceInfo? Parse(JsonElement e)
    {
        if (Text(e, "device_id") is not { } id)
        {
            return null;
        }

        return new FalconDeviceInfo(
            id, Text(e, "hostname"), Text(e, "serial_number"), Text(e, "platform_name"), Text(e, "product_type_desc"),
            Time(e, "first_seen"), Time(e, "last_seen"), Text(e, "status"),
            string.Equals(Text(e, "reduced_functionality_mode"), "yes", StringComparison.OrdinalIgnoreCase), Text(e, "agent_version"));
    }

    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
            ? v.GetString() : null;

    private static DateTimeOffset? Time(JsonElement e, string name) =>
        Text(e, name) is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;
}
