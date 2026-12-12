namespace Kintsugi.Application.Warranties;

/// <summary>
/// The warranty lookup settings as the settings page sees them, with how the last run went. No secret is returned:
/// the <c>Has*</c> fields say only whether one is stored, the contract <c>VantaSettingsDto</c> has, and the reason a
/// blank secret on save keeps the stored one. Mirrored by hand in <c>web/lib/data/models/settings_mapper.dart</c>.
/// </summary>
/// <param name="SnipeItUrl">The Snipe-IT connection's address, from <c>SnipeItSettings</c> (IP-1136): shown, not edited,
/// here; Settings > Snipe-IT owns it.</param>
/// <param name="HostsWithWarrantyDate">Hosts a vendor has given an end date for.</param>
public record WarrantySettingsDto(
    bool Enabled,
    string? HpClientId,
    bool HasHpClientSecret,
    string? SurfaceTenantId,
    string? SurfaceClientId,
    bool HasSurfaceClientSecret,
    bool HasSurfaceSubscriptionKey,
    bool IsHpConfigured,
    bool IsSurfaceConfigured,
    string? SnipeItUrl,
    bool HasSnipeItToken,
    bool IsSnipeItConfigured,
    DateTimeOffset? SurfaceEnrolledUtc,
    DateTimeOffset? LastRunUtc,
    string? LastRunSummary,
    string? LastError,
    int HostsWithWarrantyDate);
