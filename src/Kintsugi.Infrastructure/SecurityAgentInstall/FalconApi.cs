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

        // No default: a blank address used to mean US-1, and a tenant on another cloud region then got a redirect nothing explained.
        // These are not connection failures (nothing was sent), but they are kept on the settings so the screen shows them.
        if (settings.ApiBaseUrl is not { } baseUrl)
        {
            throw await RecordedAsync(settingsRepository, new ExternalServiceException("No Falcon API address is set, so nothing was sent. On Settings > CrowdStrike, enter the API address for your cloud region (US-1, US-2, EU-1 or US-GOV-1)."), cancellationToken);
        }

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var root) || root.Scheme != Uri.UriSchemeHttps)
        {
            throw await RecordedAsync(settingsRepository, new ExternalServiceException("The Falcon API base URL is not an absolute https:// URL, so nothing was sent."), cancellationToken);
        }

        // Checked again here, not only when it is saved: the client secret, and the installer or tag change this API
        // names, go where the address points, and a value saved before the allowlist or written into the database
        // would otherwise be used. Every Falcon client takes its address from here.
        return FalconSettings.IsCrowdStrikeApi(root)
            ? root
            : throw await RecordedAsync(settingsRepository, new ExternalServiceException("The Falcon API base URL is not one of CrowdStrike's API hosts, so nothing was sent."), cancellationToken);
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
                throw await FailureAsync(settingsRepository, response, "Falcon refused the API client: check the client ID and secret", cancellationToken);
            }

            using var doc = JsonDocument.Parse(await ReadBodyAsync(response, cancellationToken));
            var token = doc.RootElement.TryGetProperty("access_token", out var t) ? t.GetString() : null;
            if (string.IsNullOrEmpty(token))
            {
                throw await RecordedAsync(settingsRepository, new FalconConnectionException("Falcon returned no access token."), cancellationToken);
            }

            await ConnectedAsync(settingsRepository, cancellationToken);
            return token;
        }
        catch (HttpRequestException ex)
        {
            throw await UnreachableAsync(settingsRepository, ex, cancellationToken);
        }
        catch (JsonException)
        {
            throw await NotJsonAsync(settingsRepository, cancellationToken);
        }
    }

    /// <summary>
    /// The error for a Falcon answer that was not a success. A 301, 302, 307 or 308 is never followed (the token request carries the
    /// secret): it means the tenant is on another cloud region, and the message says which address to use when the Location header
    /// names a CrowdStrike API host. The error is also kept on the settings, to be saved with the caller's next save.
    /// </summary>
    public static async Task<ExternalServiceException> FailureAsync(
        IFalconSettingsRepository settingsRepository, HttpResponseMessage response, string hint, CancellationToken cancellationToken)
    {
        var redirect = response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;
        var message = redirect ? RedirectMessage(response.Headers.Location) : Describe(response.StatusCode, hint);
        return await RecordedAsync(settingsRepository, new FalconConnectionException(message, redirect ? FalconFailureKind.Redirect : KindOf(response.StatusCode)), cancellationToken);
    }

    public const string RegionList = "US-1, US-2, EU-1, US-GOV-1";

    internal static string RedirectMessage(Uri? location)
    {
        // Only a CrowdStrike API host is suggested: a redirect elsewhere must not become an address someone is told to type.
        if (location is { IsAbsoluteUri: true } && Uri.TryCreate($"https://{location.IdnHost}", UriKind.Absolute, out var root) && FalconSettings.IsCrowdStrikeApi(root))
        {
            return $"CrowdStrike answered from another cloud region ({root.IdnHost}). Set the API address on Settings > CrowdStrike to https://{root.IdnHost}.";
        }

        return $"CrowdStrike redirected the request: the API address is probably for the wrong cloud region ({RegionList}).";
    }

    public static async Task<ExternalServiceException> UnreachableAsync(IFalconSettingsRepository settingsRepository, HttpRequestException ex, CancellationToken cancellationToken) =>
        await RecordedAsync(settingsRepository, new FalconConnectionException($"Falcon could not be reached ({ex.HttpRequestError}).", FalconFailureKind.Network), cancellationToken);

    public static async Task<ExternalServiceException> NotJsonAsync(IFalconSettingsRepository settingsRepository, CancellationToken cancellationToken) =>
        await RecordedAsync(settingsRepository, new FalconConnectionException("Falcon answered with something that is not the expected JSON."), cancellationToken);

    /// <summary>Any Falcon call that worked: the stored error is stale. Changes the tracked settings row; the caller's save keeps it.</summary>
    public static async Task ConnectedAsync(IFalconSettingsRepository settingsRepository, CancellationToken cancellationToken) =>
        (await settingsRepository.GetAsync(cancellationToken))?.RecordConnected(DateTimeOffset.UtcNow);

    private static async Task<ExternalServiceException> RecordedAsync(IFalconSettingsRepository settingsRepository, ExternalServiceException ex, CancellationToken cancellationToken)
    {
        (await settingsRepository.GetAsync(cancellationToken))?.RecordConnectionError(ex.Message, DateTimeOffset.UtcNow);
        return ex;
    }

    /// <summary>The caller's hint ("check the client ID and secret", "check the scope") fits only 400, 401 and 403. A 5xx is
    /// CrowdStrike's problem and is tried again; any other code is just reported.</summary>
    public static string Describe(HttpStatusCode status, string hint) => (int)status switch
    {
        429 => "Falcon rate-limited the request (HTTP 429).",
        400 or 401 or 403 => $"{hint} (HTTP {(int)status}).",
        >= 500 and <= 599 => $"Falcon had a problem on its side (HTTP {(int)status}); it is tried again.",
        _ => $"Falcon did not accept the request (HTTP {(int)status}).",
    };

    public static FalconFailureKind KindOf(HttpStatusCode status) => (int)status switch
    {
        400 or 401 => FalconFailureKind.Auth,
        403 => FalconFailureKind.Permission,
        429 => FalconFailureKind.RateLimit,
        >= 500 and <= 599 => FalconFailureKind.Server,
        _ => FalconFailureKind.Other,
    };

    /// <summary>
    /// The body as text, refused when it is over <see cref="MaxResponseBytes"/>. The cap is enforced **while reading**, not only from
    /// <c>Content-Length</c>: a chunked answer has none, and would otherwise be read whole. At most the limit plus one byte is read.
    /// The text is UTF-8, which is what Falcon's JSON is.
    /// </summary>
    public static async Task<string> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        const string tooLarge = "Falcon's answer is larger than the limit.";
        if (response.Content.Headers.ContentLength > MaxResponseBytes)
        {
            throw new ExternalServiceException(tooLarge);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
            {
                throw new ExternalServiceException(tooLarge);
            }

            buffer.Write(chunk, 0, read);
        }

        return System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }
}
