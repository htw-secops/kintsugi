using Kintsugi.Application.AssetRegister;

namespace Kintsugi.Application.Common.Interfaces;

/// <summary>Reads the asset register's feed with an ID token for this server's own identity, minted for
/// <paramref name="endpointUrl"/> as its audience. Throws <see cref="Exceptions.ExternalServiceException"/> for anything
/// but a 200 with the expected JSON — a 401 included, which the pull treats as "no data", never as an empty register.</summary>
public interface IAssetRegisterClient
{
    Task<AssetRegisterResponse> FetchAsync(string endpointUrl, CancellationToken cancellationToken);
}
