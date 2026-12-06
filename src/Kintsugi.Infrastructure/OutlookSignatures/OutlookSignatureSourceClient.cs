using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.OutlookSignatures;

namespace Kintsugi.Infrastructure.OutlookSignatures;

/// <summary>
/// Fetches the signature source's bulk read with an ID token for this server's own identity. The fetch itself, and
/// what keeps the token at the configured address, is <see cref="IdTokenJsonFetch"/>, which the asset register's
/// client shares.
/// </summary>
public class OutlookSignatureSourceClient : IOutlookSignatureSourceClient
{
    /// <summary>The cap <see cref="IdTokenJsonFetch"/> applies to the body.</summary>
    public const long MaxResponseBytes = IdTokenJsonFetch.MaxResponseBytes;

    /// <summary>How long the body may take once the headers have arrived. Settable only so a test need not
    /// wait a minute; nothing else changes it.</summary>
    public TimeSpan BodyTimeout { get; init; } = TimeSpan.FromSeconds(60);

    private readonly HttpClient _http;
    private readonly IGoogleIdTokenProvider _tokens;

    public OutlookSignatureSourceClient(HttpClient http, IGoogleIdTokenProvider tokens)
    {
        _http = http;
        _tokens = tokens;
    }

    public Task<OutlookSignatureSourceResponse> FetchAsync(string endpointUrl, CancellationToken cancellationToken) =>
        IdTokenJsonFetch.FetchAsync<OutlookSignatureSourceResponse>(_http, _tokens, endpointUrl, "signature source", BodyTimeout, cancellationToken);
}
