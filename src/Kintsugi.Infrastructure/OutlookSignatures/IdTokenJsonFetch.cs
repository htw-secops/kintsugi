using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.OutlookSignatures;

/// <summary>
/// One GET of a JSON feed with an ID token for this server's own identity: the Outlook signature source's bulk read
/// and the asset register's feed (IP-1011) both go through here, so the rules below hold for both.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The token goes to the configured https address and nowhere else.</strong> Three things hold that: the URL
/// is checked for https here, before a token is even minted; redirects are not followed — each caller's primary
/// handler is registered with <c>AllowAutoRedirect = false</c> in <c>DependencyInjection</c>, so a 3xx is an error
/// rather than a second request; and header values are redacted from the HTTP client's own logging. The audience is
/// the address the token is sent to, byte for byte. The token is never put into a message, so nothing this throws
/// can carry it into a stored <c>LastError</c>.
/// </para>
/// <para>
/// The body is read up to <see cref="MaxResponseBytes"/> and no further, within a deadline of its own. Every failure is
/// an <see cref="ExternalServiceException"/> naming the status or the check, never quoting the body.
/// </para>
/// </remarks>
public static class IdTokenJsonFetch
{
    /// <summary>64 MiB: hundreds of times a real organisation's answer, and a bound on memory.</summary>
    public const long MaxResponseBytes = 64L * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task<T> FetchAsync<T>(
        HttpClient http, IGoogleIdTokenProvider tokens, string endpointUrl, string source, TimeSpan bodyTimeout, CancellationToken cancellationToken)
        where T : class
    {
        if (!OutlookSignatureSourceSettings.IsHttpsUrl(endpointUrl))
        {
            throw new ExternalServiceException("The endpoint URL is not an absolute https:// URL, so no token was sent.");
        }

        // The audience is the address the token is about to be sent to, byte for byte — so a token minted here
        // is good at that address only, and no setting can ask for a token meant for anything else.
        var token = await tokens.GetAsync(endpointUrl, cancellationToken);

        using var request = new HttpRequestMessage(HttpMethod.Get, endpointUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new ExternalServiceException($"Could not reach the {source}: {ex.Message}", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ExternalServiceException($"The {source} did not answer in time.", ex);
        }

        using (response)
        {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new ExternalServiceException(
                    $"The {source} refused this server's identity (HTTP {(int)response.StatusCode}). The token's audience is "
                    + "the endpoint URL exactly as saved: check the source expects that string, and lists this server's service account as a reader.");
            }

            if ((int)response.StatusCode is >= 300 and < 400)
            {
                throw new ExternalServiceException(
                    $"The {source} answered with a redirect (HTTP {(int)response.StatusCode}). Redirects are not followed, "
                    + "so the token only ever goes to the configured address: set the endpoint URL to the final address.");
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new ExternalServiceException($"The {source} answered HTTP {(int)response.StatusCode}.");
            }

            if (response.Content.Headers.ContentLength > MaxResponseBytes)
            {
                throw new ExternalServiceException($"The {source}'s response is over {MaxResponseBytes / (1024 * 1024)} MiB.");
            }

            // HttpClient.Timeout stops at the headers when ResponseHeadersRead is used, so the body gets a
            // deadline of its own. Without it a source that sends headers and then stalls would hold this pull
            // — and every later hourly one — for ever, with nothing recorded.
            using var bodyDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bodyDeadline.CancelAfter(bodyTimeout);
            try
            {
                await using var body = await response.Content.ReadAsStreamAsync(bodyDeadline.Token);
                using var buffer = new MemoryStream();
                await CopyCappedAsync(body, buffer, source, bodyDeadline.Token);
                buffer.Position = 0;

                return await JsonSerializer.DeserializeAsync<T>(buffer, JsonOptions, cancellationToken)
                    ?? throw new ExternalServiceException($"The {source}'s response was empty.");
            }
            catch (JsonException)
            {
                // The parser's message can quote the body, which holds people's data. Say only where.
                throw new ExternalServiceException($"The {source}'s response is not the expected JSON.");
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new ExternalServiceException(
                    $"The {source} did not finish its response within {bodyTimeout.TotalSeconds:0} seconds.", ex);
            }
            catch (IOException ex)
            {
                throw new ExternalServiceException($"Reading the {source}'s response failed: {ex.Message}", ex);
            }
        }
    }

    private static async Task CopyCappedAsync(Stream body, Stream destination, string source, CancellationToken cancellationToken)
    {
        var chunk = new byte[81920];
        long total = 0;
        int read;
        while ((read = await body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            total += read;
            if (total > MaxResponseBytes)
            {
                throw new ExternalServiceException($"The {source}'s response is over {MaxResponseBytes / (1024 * 1024)} MiB.");
            }

            await destination.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }
    }
}
