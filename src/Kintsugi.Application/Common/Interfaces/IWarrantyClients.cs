using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

/// <summary>The one <see cref="WarrantySettings"/> row, if an administrator has saved it.</summary>
public interface IWarrantySettingsRepository
{
    Task<WarrantySettings?> GetAsync(CancellationToken cancellationToken);

    Task AddAsync(WarrantySettings settings, CancellationToken cancellationToken);
}

/// <summary>HP's Warranty API (<c>warranty.api.hp.com</c>), implemented by <c>HpWarrantyClient</c>.</summary>
public interface IHpWarrantyClient
{
    /// <summary>
    /// Each serial HP gave a definite answer for: its latest warranty end date, or null when HP does not know the
    /// serial. A serial whose lookup failed is left out, so the caller asks again next run. Throws
    /// <see cref="Exceptions.ExternalServiceException"/> when HP refuses the credentials.
    /// </summary>
    Task<IReadOnlyDictionary<string, DateTimeOffset?>> LookUpAsync(
        string clientId, string clientSecret, IReadOnlyList<string> serialNumbers, CancellationToken cancellationToken);
}

/// <summary>Microsoft's Surface API Management Service (<c>surface.ams.microsoft.com</c>), implemented by
/// <c>SurfaceWarrantyClient</c>.</summary>
public interface ISurfaceWarrantyClient
{
    /// <summary>Asks Microsoft to start scanning the tenant's Intune-enrolled Surfaces for warranty data.</summary>
    Task EnrollAsync(SurfaceCredentials credentials, CancellationToken cancellationToken);

    /// <summary>
    /// Every Surface in the export, keyed by upper-case serial number, with its latest warranty end date. Null when
    /// Microsoft has no export yet: its first scan after enrolment takes up to five business days. Throws
    /// <see cref="Exceptions.ExternalServiceException"/> on any other failure.
    /// </summary>
    Task<IReadOnlyDictionary<string, DateTimeOffset>?> ExportAsync(SurfaceCredentials credentials, CancellationToken cancellationToken);
}

/// <summary>Snipe-IT's asset list (<c>/api/v1/hardware</c>), implemented by <c>SnipeItWarrantyClient</c>.</summary>
public interface ISnipeItWarrantyClient
{
    /// <summary>
    /// Every asset Snipe-IT has a warranty expiry for, keyed by upper-case serial number. Throws
    /// <see cref="Exceptions.ExternalServiceException"/> on any failure, including a read that came back short: a
    /// partial list would look like assets with no warranty, not like an error.
    /// </summary>
    Task<IReadOnlyDictionary<string, DateTimeOffset>> ListWarrantiesAsync(string baseUrl, string token, CancellationToken cancellationToken);
}

public record SurfaceCredentials(string TenantId, string ClientId, string ClientSecret, string SubscriptionKey);

/// <summary>Starts a warranty lookup soon rather than at the next scheduled run. Implemented by
/// <c>WarrantyLookupBackgroundService</c>.</summary>
public interface IWarrantyLookupTrigger
{
    void Wake();
}
