using System.Net;
using System.Text.Json;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.SecurityAgentInstall;

/// <summary>
/// The parts of talking to Falcon that every Falcon client here shares: where the API is, getting an OAuth token from the
/// saved client id and secret, and turning an error into a message that carries no secret. Settings are read on every
/// call, so a rotated secret works at once.
/// </summary>
internal static class FalconApi
{
    public const long MaxResponseBytes = 8L * 1024 * 1024;

    public static async Task<Uri> RootAsync(IFalconSettingsRepository settingsRepository, CancellationToken cancellationToken)
    {
        var settings = await settingsRepository.GetAsync(cancellationToken);
        if (settings is null || !settings.IsConfigured)
        {
            throw new ExternalServiceException("Falcon is not set up: save the API client ID and secret first.");
        }

        var baseUrl = settings.ApiBaseUrl ?? FalconSettings.DefaultApiBaseUrl;
        return Uri.TryCreate(baseUrl, UriKind.Absolute, out var root) && root.Scheme == Uri.UriSchemeHttps
            ? root
            : throw new ExternalServiceException("The Falcon API base URL is not an absolute https:// URL, so nothing was sent.");
    }

    public static async Task<string> TokenAsync(HttpClient http, IFalconSettingsRepository settingsRepository, Uri root, CancellationToken cancellationToken)
    {
        var settings = (await settingsRepository.GetAsync(cancellationToken))!;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(root, "/oauth2/token"))
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["client_id"] = settings.ClientId!, ["client_secret"] = settings.ClientSecret! }),
            };
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new ExternalServiceException(Describe(response.StatusCode, "Falcon refused the API client: check the client ID and secret"));
            }

            using var doc = JsonDocument.Parse(await ReadBodyAsync(response, cancellationToken));
            var token = doc.RootElement.TryGetProperty("access_token", out var t) ? t.GetString() : null;
            return string.IsNullOrEmpty(token) ? throw new ExternalServiceException("Falcon returned no access token.") : token;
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

    public static string Describe(HttpStatusCode status, string hint) =>
        status == HttpStatusCode.TooManyRequests ? "Falcon rate-limited the request (HTTP 429)." : $"{hint} (HTTP {(int)status}).";

    public static async Task<string> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken) =>
        response.Content.Headers.ContentLength > MaxResponseBytes
            ? throw new ExternalServiceException("Falcon's answer is larger than the limit.")
            : await response.Content.ReadAsStringAsync(cancellationToken);
}
