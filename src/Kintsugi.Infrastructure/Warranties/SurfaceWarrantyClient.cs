using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.VisualBasic.FileIO;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Infrastructure.Warranties;

/// <summary>
/// Microsoft's Surface API Management Service, the one supported way to read Surface warranties by machine
/// (github.com/microsoft/SurfaceApiManagementService). Every call carries an Entra client-credentials token for the
/// service's app id and the developer portal's subscription key.
/// </summary>
/// <remarks>
/// <para>
/// It is not a per-serial lookup. The tenant is enrolled once, Microsoft scans its Intune-enrolled Surfaces (the
/// first scan takes up to five business days, then every two weeks), and the export is a CSV of all of them. So a
/// Surface that is not in Intune is not in it, and the export is matched against every host by serial number.
/// </para>
/// <para>
/// Access is granted by Microsoft on request (surfaceapimanagement@microsoft.com) to a tenant with at least 50
/// Intune-registered Surfaces and a validated Surface Management Portal account.
/// </para>
/// </remarks>
public class SurfaceWarrantyClient : ISurfaceWarrantyClient
{
    /// <summary>The Surface API Management Service's own app id: the token's audience.</summary>
    private const string ServiceAppId = "76bd8628-ca60-441c-9d83-06503cbfd9c5";
    private const string BaseUrl = "https://surface.ams.microsoft.com/api/external/warranty";

    private readonly HttpClient _http;

    public SurfaceWarrantyClient(HttpClient http)
    {
        _http = http;
    }

    public async Task EnrollAsync(SurfaceCredentials credentials, CancellationToken cancellationToken)
    {
        using var request = await AuthorizedAsync(HttpMethod.Put, BaseUrl + "/enrollment", credentials, cancellationToken);
        using var response = await SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new ExternalServiceException($"Microsoft refused to enrol the tenant for warranty scanning ({(int)response.StatusCode}).");
        }
    }

    public async Task<IReadOnlyDictionary<string, DateTimeOffset>?> ExportAsync(SurfaceCredentials credentials, CancellationToken cancellationToken)
    {
        using var request = await AuthorizedAsync(HttpMethod.Get, BaseUrl + "/export", credentials, cancellationToken);
        using var response = await SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new ExternalServiceException($"Microsoft refused the warranty export ({(int)response.StatusCode}).");
        }

        var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        if (!body.TryGetProperty("downloadUrl", out var urlElement)
            || !Uri.TryCreate(urlElement.GetString(), UriKind.Absolute, out var downloadUrl)
            || downloadUrl.Scheme != Uri.UriSchemeHttps)
        {
            throw new ExternalServiceException("Microsoft's warranty export carried no https download link.");
        }

        // A pre-signed link: no token or subscription key goes with it.
        using var download = new HttpRequestMessage(HttpMethod.Get, downloadUrl);
        using var csv = await SendAsync(download, cancellationToken);
        if (!csv.IsSuccessStatusCode)
        {
            throw new ExternalServiceException($"Microsoft's warranty export could not be downloaded ({(int)csv.StatusCode}).");
        }

        return ParseExport(await csv.Content.ReadAsStringAsync(cancellationToken));
    }

    /// <summary>
    /// Each serial's latest end date in the export. Microsoft does not document the CSV's columns, so they are found
    /// by name: the first whose header says "serial", and every one whose header says "end date" (a device with
    /// several coverages may have several, or several rows). Rows without a readable date are skipped.
    /// </summary>
    /// <remarks>shortcut: dates are read as invariant (ISO or US month-first); if a live export turns out to write
    /// day-first dates, parse with that format explicitly.</remarks>
    public static IReadOnlyDictionary<string, DateTimeOffset> ParseExport(string csv)
    {
        using var parser = new TextFieldParser(new StringReader(csv.TrimStart('﻿')))
        {
            TextFieldType = FieldType.Delimited,
            HasFieldsEnclosedInQuotes = true,
            TrimWhiteSpace = true,
        };
        parser.SetDelimiters(",");

        var header = parser.ReadFields() ?? [];
        var serialColumn = Array.FindIndex(header, h => h.Contains("serial", StringComparison.OrdinalIgnoreCase));
        var endColumns = header
            .Select((name, index) => (Letters: Regex.Replace(name.ToLowerInvariant(), "[^a-z]", string.Empty), Index: index))
            .Where(c => c.Letters.Contains("enddate"))
            .Select(c => c.Index)
            .ToArray();
        if (serialColumn < 0 || endColumns.Length == 0)
        {
            throw new ExternalServiceException(
                $"Microsoft's warranty export has no serial number or end date column. Its columns: {string.Join(", ", header)}.");
        }

        var latest = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        while (!parser.EndOfData)
        {
            var row = parser.ReadFields();
            if (row is null || row.Length <= serialColumn || string.IsNullOrWhiteSpace(row[serialColumn]))
            {
                continue;
            }

            var serial = row[serialColumn].Trim().ToUpperInvariant();
            foreach (var column in endColumns.Where(c => c < row.Length))
            {
                if (DateTimeOffset.TryParse(row[column], CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var end)
                    && (!latest.TryGetValue(serial, out var known) || end > known))
                {
                    latest[serial] = end;
                }
            }
        }

        return latest;
    }

    private async Task<HttpRequestMessage> AuthorizedAsync(HttpMethod method, string url, SurfaceCredentials credentials, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GetTokenAsync(credentials, cancellationToken));
        request.Headers.Add("Ocp-Apim-Subscription-Key", credentials.SubscriptionKey);
        return request;
    }

    private async Task<string> GetTokenAsync(SurfaceCredentials credentials, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"https://login.microsoftonline.com/{Uri.EscapeDataString(credentials.TenantId)}/oauth2/v2.0/token")
        {
            Content = new FormUrlEncodedContent(
            [
                new("grant_type", "client_credentials"),
                new("client_id", credentials.ClientId),
                new("client_secret", credentials.ClientSecret),
                new("scope", $"{ServiceAppId}/.default"),
            ]),
        };

        using var response = await SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new ExternalServiceException(
                $"Entra refused the tenant ID, application ID or client secret (token request answered {(int)response.StatusCode}).");
        }

        var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        return body.TryGetProperty("access_token", out var token) && token.GetString() is { Length: > 0 } value
            ? value
            : throw new ExternalServiceException("Entra's token response carried no access token.");
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await _http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new ExternalServiceException($"Microsoft could not be reached: {ex.Message}", ex);
        }
    }
}
