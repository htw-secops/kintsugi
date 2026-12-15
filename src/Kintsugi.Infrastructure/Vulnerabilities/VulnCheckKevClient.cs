using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Infrastructure.Vulnerabilities;

/// <inheritdoc cref="IVulnCheckKevClient" />
/// <remarks>
/// The token comes from <c>VULNCHECK_API_TOKEN</c> in the server's environment, like <c>AGENT_API_BASE_URL</c>: it is a
/// secret, so it is not in any tracked file. It goes in the Authorization header only, never the URL, which logs keep.
/// A token VulnCheck has not seen for 30 days expires; the hourly refresh keeps it alive.
/// </remarks>
public class VulnCheckKevClient : IVulnCheckKevClient
{
    /// <summary>Fixed on purpose, as CISA's is: whoever the address names decides what this server calls exploited.</summary>
    public const string IndexUrl = "https://api.vulncheck.com/v3/index/vulncheck-kev";

    /// <summary>Text longer than this is cut: it is outsiders' prose, and a mail to a vendor does not need an essay.</summary>
    private const int MaxText = 1000;

    private static readonly Regex CveShape = new(@"^CVE-\d{4}-\d{4,7}$", RegexOptions.Compiled);

    private readonly HttpClient _httpClient;
    private readonly string? _token;

    public VulnCheckKevClient(HttpClient httpClient, IConfiguration configuration)
    {
        _httpClient = httpClient;
        _httpClient.Timeout = TimeSpan.FromSeconds(60);
        // A bare .NET client sends no User-Agent, which API gateways commonly refuse with a 403. A generic product name,
        // never a person's, an address or a version that would tell VulnCheck more than it needs.
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Kintsugi");
        var token = configuration["VULNCHECK_API_TOKEN"];
        _token = string.IsNullOrWhiteSpace(token) ? null : token.Trim();
    }

    public bool IsConfigured => _token is not null;

    public async Task<IReadOnlyList<VulnCheckEntry>> GetRecentAsync(
        DateTimeOffset sinceUtc, int limit, CancellationToken cancellationToken)
    {
        if (_token is null)
        {
            throw new ExternalServiceException("No VulnCheck token is configured (VULNCHECK_API_TOKEN).");
        }

        // updatedAtStartDate takes a day; a little earlier than asked is harmless, a later one would miss entries.
        var url = $"{IndexUrl}?updatedAtStartDate={sinceUtc.UtcDateTime:yyyy-MM-dd}&limit={Math.Clamp(limit, 1, 100)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);

        VulnCheckResponse? response;
        try
        {
            using var reply = await _httpClient.SendAsync(request, cancellationToken);
            if (!reply.IsSuccessStatusCode)
            {
                // The status only: the reply may echo the request, and this message ends up on the settings screen.
                throw new ExternalServiceException($"VulnCheck answered {(int)reply.StatusCode} {reply.ReasonPhrase}.");
            }

            response = await reply.Content.ReadFromJsonAsync<VulnCheckResponse>(cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new ExternalServiceException("Could not reach VulnCheck.", ex);
        }

        if (response?.Data is null)
        {
            throw new ExternalServiceException("The VulnCheck response contained no data.");
        }

        var entries = new List<VulnCheckEntry>();
        foreach (var item in response.Data)
        {
            if (item.AddedUtc is not { } added)
            {
                continue;
            }

            // One entry can name several CVEs; each is its own row here. A string that is not shaped like a CVE id is
            // dropped rather than stored, since the value becomes a database key.
            foreach (var cve in item.Cve ?? new List<string>())
            {
                var id = cve?.Trim().ToUpperInvariant();
                if (id is null || !CveShape.IsMatch(id))
                {
                    continue;
                }

                entries.Add(new VulnCheckEntry(
                    id, Cut(item.VendorProject), Cut(item.Product), Cut(item.VulnerabilityName), added,
                    Cut(item.ShortDescription), item.Canary));
            }
        }

        return entries;
    }

    private static string? Cut(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Length <= MaxText ? text.Trim() : text[..MaxText].Trim();

    private record VulnCheckResponse([property: JsonPropertyName("data")] List<VulnCheckItem>? Data);

    private record VulnCheckItem(
        [property: JsonPropertyName("vendorProject")] string? VendorProject,
        [property: JsonPropertyName("product")] string? Product,
        [property: JsonPropertyName("vulnerabilityName")] string? VulnerabilityName,
        [property: JsonPropertyName("shortDescription")] string? ShortDescription,
        [property: JsonPropertyName("cve")] List<string>? Cve,
        [property: JsonPropertyName("date_added")] DateTimeOffset? AddedUtc,
        [property: JsonPropertyName("reported_exploited_by_vulncheck_canaries")] bool Canary);
}
