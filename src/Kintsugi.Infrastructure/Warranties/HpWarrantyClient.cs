using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Infrastructure.Warranties;

/// <summary>
/// HP's Warranty API: a client-credentials token, then one asynchronous job per serial — create it, poll it until
/// <c>COMPLETED</c>, read its results.
/// </summary>
/// <remarks>
/// <para>
/// Access is granted by HP, not self-service: register at developers.hp.com and ask for the Warranty API through
/// HP (warrantyapi.customers@hp.com, via the account manager). HP retired the synchronous
/// <c>/productwarranty/v2/queries</c> in 2026; the shapes here follow GLPI's manufacturersimports, fixed against the
/// live jobs API in October 2026, and NN.HpWarranty. They have not been run against HP from here yet.
/// </para>
/// <para>
/// The warranty end is the latest <c>serviceObligationLineItemEndDate</c> across the result's offers, so a care pack
/// that outlasts the base warranty counts. No date at all is read as "HP does not know this serial".
/// </para>
/// </remarks>
public class HpWarrantyClient : IHpWarrantyClient
{
    private const string BaseUrl = "https://warranty.api.hp.com";
    private const string JobsUrl = BaseUrl + "/productwarranty/v2/jobs";

    private static readonly string[] FailedStatuses = ["FAILED", "ERROR", "CANCELLED", "EXPIRED"];

    private readonly HttpClient _http;
    private readonly ILogger<HpWarrantyClient> _logger;

    public HpWarrantyClient(HttpClient http, ILogger<HpWarrantyClient> logger)
    {
        _http = http;
        _logger = logger;
    }

    /// <summary>How long to wait between polls of a job. Settable so tests do not sleep.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long a job may take before its serial is left for the next run.</summary>
    public TimeSpan JobTimeout { get; init; } = TimeSpan.FromSeconds(90);

    public async Task<IReadOnlyDictionary<string, DateTimeOffset?>> LookUpAsync(
        string clientId, string clientSecret, IReadOnlyList<string> serialNumbers, CancellationToken cancellationToken)
    {
        var token = await GetTokenAsync(clientId, clientSecret, cancellationToken);
        var answers = new Dictionary<string, DateTimeOffset?>(StringComparer.OrdinalIgnoreCase);

        foreach (var serial in serialNumbers.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (await RunJobAsync(token, serial, cancellationToken) is { } results)
                {
                    answers[serial] = LatestEndDate(results);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException
                                           || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
            {
                _logger.LogWarning("HP warranty lookup failed for one serial: {Error}", ex.Message);
            }
        }

        return answers;
    }

    /// <summary>The latest offer end date in a job's results, or null when there is none.</summary>
    public static DateTimeOffset? LatestEndDate(JsonElement results)
    {
        DateTimeOffset? latest = null;
        foreach (var product in results.ValueKind == JsonValueKind.Array ? results.EnumerateArray() : Enumerable.Repeat(results, 1))
        {
            if (product.ValueKind != JsonValueKind.Object || !product.TryGetProperty("offers", out var offers) || offers.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var offer in offers.EnumerateArray())
            {
                if (offer.ValueKind == JsonValueKind.Object
                    && offer.TryGetProperty("serviceObligationLineItemEndDate", out var end)
                    && end.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(end.GetString(), CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date)
                    && (latest is null || date > latest))
                {
                    latest = date;
                }
            }
        }

        return latest;
    }

    private async Task<string> GetTokenAsync(string clientId, string clientSecret, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/oauth/v1/token")
        {
            Content = new FormUrlEncodedContent([new("grant_type", "client_credentials")]),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}")));

        using var response = await SendAsync(request, "token", cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new ExternalServiceException($"HP refused the client ID and secret (token request answered {(int)response.StatusCode}).");
        }

        var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        return body.TryGetProperty("access_token", out var token) && token.GetString() is { Length: > 0 } value
            ? value
            : throw new ExternalServiceException("HP's token response carried no access token.");
    }

    /// <summary>The job's results, or null when the job failed or ran out of time.</summary>
    private async Task<JsonElement?> RunJobAsync(string token, string serial, CancellationToken cancellationToken)
    {
        using var create = Authorized(HttpMethod.Post, JobsUrl, token);
        create.Content = JsonContent.Create(new[] { new { sn = serial } });
        using var created = await SendAsync(create, "job", cancellationToken);
        if (!created.IsSuccessStatusCode)
        {
            _logger.LogWarning("HP refused a warranty job ({Status})", (int)created.StatusCode);
            return null;
        }

        var job = await created.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        if (!job.TryGetProperty("jobId", out var idElement) || idElement.GetString() is not { Length: > 0 } jobId)
        {
            return null;
        }

        var deadline = DateTimeOffset.UtcNow + JobTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(PollInterval, cancellationToken);

            using var poll = Authorized(HttpMethod.Get, $"{JobsUrl}/{Uri.EscapeDataString(jobId)}", token);
            using var polled = await SendAsync(poll, "job status", cancellationToken);
            var state = await polled.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            var status = state.TryGetProperty("status", out var s) ? s.GetString()?.Trim().ToUpperInvariant() : null;

            if (status == "COMPLETED")
            {
                using var fetch = Authorized(HttpMethod.Get, $"{JobsUrl}/{Uri.EscapeDataString(jobId)}/results", token);
                using var results = await SendAsync(fetch, "job results", cancellationToken);
                return results.IsSuccessStatusCode ? await results.Content.ReadFromJsonAsync<JsonElement>(cancellationToken) : null;
            }

            if (status is not null && FailedStatuses.Contains(status))
            {
                _logger.LogWarning("HP warranty job ended {Status}", status);
                return null;
            }
        }

        _logger.LogWarning("HP warranty job did not finish within {Timeout}", JobTimeout);
        return null;
    }

    private static HttpRequestMessage Authorized(HttpMethod method, string url, string token)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, string what, CancellationToken cancellationToken)
    {
        try
        {
            return await _http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex) when (what == "token")
        {
            throw new ExternalServiceException($"HP's warranty API could not be reached: {ex.Message}", ex);
        }
    }
}
