using Kintsugi.Application.AssetRegister;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Infrastructure.OutlookSignatures;

namespace Kintsugi.Infrastructure.AssetRegister;

/// <summary>
/// Fetches the asset register's feed with an ID token for this server's own identity (IP-1011), through the same
/// <see cref="IdTokenJsonFetch"/> the Outlook signature source uses: https only, audience = the URL, no redirects,
/// a capped body, and nothing in an error that could carry the token or a device's data.
/// </summary>
public class AssetRegisterClient : IAssetRegisterClient
{
    /// <summary>How long the body may take once the headers have arrived. Settable only for tests.</summary>
    public TimeSpan BodyTimeout { get; init; } = TimeSpan.FromSeconds(60);

    private readonly HttpClient _http;
    private readonly IGoogleIdTokenProvider _tokens;

    public AssetRegisterClient(HttpClient http, IGoogleIdTokenProvider tokens)
    {
        _http = http;
        _tokens = tokens;
    }

    public Task<AssetRegisterResponse> FetchAsync(string endpointUrl, CancellationToken cancellationToken) =>
        IdTokenJsonFetch.FetchAsync<AssetRegisterResponse>(_http, _tokens, endpointUrl, "asset register", BodyTimeout, cancellationToken);
}
