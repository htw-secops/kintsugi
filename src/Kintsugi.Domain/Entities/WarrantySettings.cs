using Kintsugi.Domain.Common;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// Singleton configuration for looking up each host's warranty end date from its manufacturer, and how the last
/// run went. The run itself is <c>LookUpWarrantiesCommandHandler</c>; what it finds is kept on <see cref="Host"/>.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The manufacturers themselves, deliberately, and not NinjaOne.</strong> NinjaOne's API carries a warranty
/// date for most of this fleet, but Kintsugi is meant to replace it, and a feature read from it would stop the day it
/// went. The two vendors here are the fleet's two: HP's Warranty API and Microsoft's Surface API Management Service.
/// Both need the vendor to approve access first, which is why every credential is a setting rather than a constant.
/// </para>
/// <para>
/// The free routes community scripts used are gone, which is why earlier attempts at Surface failed:
/// <c>surfacewarrantyservice.azurewebsites.net</c> (PSWarranty's Get-MSWarranty) answers 403 "This web app is
/// stopped", and HP's public check is behind a CAPTCHA.
/// </para>
/// <para>
/// <strong>Snipe-IT is the fallback, not a vendor.</strong> It is HTW's own asset register, and its
/// <c>warranty_expires</c> (purchase date plus warranty months) is used for any host no manufacturer dated: until
/// Intune is ready the Surfaces' dates reach it from NinjaOne by gwtools' <c>backfill-snipe-warranty-from-ninja</c>,
/// and it covers makes neither vendor lookup does. A manufacturer's answer always wins over it.
/// </para>
/// <para>
/// Secrets are never returned to the settings page (<c>WarrantySettingsDto</c> says only whether each is stored), and
/// a blank secret on save keeps the stored one — the contract <see cref="VantaSettings"/> has.
/// </para>
/// </remarks>
public class WarrantySettings : BaseEntity
{
    public const string SourceHp = "HP";
    public const string SourceMicrosoft = "Microsoft";
    public const string SourceSnipeIt = "Snipe-IT";

    public const int MaxIdLength = 200;
    public const int MaxSecretLength = 512;
    public const int MaxTextLength = 1000;
    public const int MaxUrlLength = 512;

    /// <summary>Whether the daily lookup runs. Switching it off keeps the dates already found.</summary>
    public bool Enabled { get; private set; }

    /// <summary>The HP Warranty API application's key (developers.hp.com, approved through HP).</summary>
    public string? HpClientId { get; private set; }

    public string? HpClientSecret { get; private set; }

    /// <summary>The Entra tenant whose Intune holds the Surfaces, as given to Microsoft at onboarding.</summary>
    public string? SurfaceTenantId { get; private set; }

    /// <summary>The Entra app registration in that tenant, also as given to Microsoft at onboarding.</summary>
    public string? SurfaceClientId { get; private set; }

    public string? SurfaceClientSecret { get; private set; }

    /// <summary>The <c>Ocp-Apim-Subscription-Key</c> from the Surface API Management Service developer portal.</summary>
    public string? SurfaceSubscriptionKey { get; private set; }

    /// <summary>The Snipe-IT server's address, https only: the API token travels to it.</summary>
    public string? SnipeItUrl { get; private set; }

    /// <summary>A Snipe-IT API token. Snipe tokens act as the user who made them, so it should belong to a user that
    /// can only view assets.</summary>
    public string? SnipeItToken { get; private set; }

    /// <summary>When this server enrolled the tenant for Microsoft's warranty scan. Enrolment is asked for once:
    /// Microsoft's first scan takes up to five business days, and asking again is not known to be harmless.</summary>
    public DateTimeOffset? SurfaceEnrolledUtc { get; private set; }

    public DateTimeOffset? LastRunUtc { get; private set; }

    /// <summary>What the last run found, in words fit for the settings page ("HP: 41 found, 3 not found").</summary>
    public string? LastRunSummary { get; private set; }

    /// <summary>Why part of the last run failed, in words fit for the settings page. Never a secret or a token: only
    /// a status code and which call refused.</summary>
    public string? LastError { get; private set; }

    private WarrantySettings()
    {
    }

    public bool IsHpConfigured => HpClientId is not null && HpClientSecret is not null;

    public bool IsSurfaceConfigured =>
        SurfaceTenantId is not null && SurfaceClientId is not null && SurfaceClientSecret is not null && SurfaceSubscriptionKey is not null;

    public bool IsSnipeItConfigured => SnipeItUrl is not null && SnipeItToken is not null;

    /// <summary>Whether <paramref name="value"/> is an absolute https URL with no credentials in it.</summary>
    public static bool IsHttpsUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo);

    public static WarrantySettings Create(
        bool enabled, string? hpClientId, string? hpClientSecret,
        string? surfaceTenantId, string? surfaceClientId, string? surfaceClientSecret, string? surfaceSubscriptionKey,
        string? snipeItUrl, string? snipeItToken)
    {
        var settings = new WarrantySettings();
        settings.Apply(enabled, hpClientId, hpClientSecret, surfaceTenantId, surfaceClientId, surfaceClientSecret, surfaceSubscriptionKey,
            snipeItUrl, snipeItToken);
        return settings;
    }

    public void Update(
        bool enabled, string? hpClientId, string? hpClientSecret,
        string? surfaceTenantId, string? surfaceClientId, string? surfaceClientSecret, string? surfaceSubscriptionKey,
        string? snipeItUrl, string? snipeItToken)
    {
        Apply(enabled, hpClientId, hpClientSecret, surfaceTenantId, surfaceClientId, surfaceClientSecret, surfaceSubscriptionKey,
            snipeItUrl, snipeItToken);
        MarkUpdated();
    }

    public void MarkSurfaceEnrolled(DateTimeOffset at)
    {
        SurfaceEnrolledUtc = at;
        MarkUpdated();
    }

    public void RecordRun(string summary, string? error, DateTimeOffset at)
    {
        LastRunUtc = at;
        LastRunSummary = Cut(summary);
        LastError = string.IsNullOrWhiteSpace(error) ? null : Cut(error);
        MarkUpdated();
    }

    private void Apply(
        bool enabled, string? hpClientId, string? hpClientSecret,
        string? surfaceTenantId, string? surfaceClientId, string? surfaceClientSecret, string? surfaceSubscriptionKey,
        string? snipeItUrl, string? snipeItToken)
    {
        var snipeUrl = Normalize(snipeItUrl);
        if (snipeUrl is not null && (snipeUrl.Length > MaxUrlLength || !IsHttpsUrl(snipeUrl)))
        {
            throw new DomainException("The Snipe-IT address must be an absolute https:// URL: the API token is sent to it.");
        }

        var tenant = Normalize(surfaceTenantId);
        if (tenant != SurfaceTenantId)
        {
            // A different tenant has not been enrolled yet.
            SurfaceEnrolledUtc = null;
        }

        HpClientId = Normalize(hpClientId);
        HpClientSecret = Normalize(hpClientSecret) ?? HpClientSecret;
        SurfaceTenantId = tenant;
        SurfaceClientId = Normalize(surfaceClientId);
        SurfaceClientSecret = Normalize(surfaceClientSecret) ?? SurfaceClientSecret;
        SurfaceSubscriptionKey = Normalize(surfaceSubscriptionKey) ?? SurfaceSubscriptionKey;
        SnipeItUrl = snipeUrl;
        SnipeItToken = Normalize(snipeItToken) ?? SnipeItToken;

        // Enabling with neither vendor complete would leave a daily run that does nothing with nobody told, so the
        // invariant lives here as well as in the validator, as VantaSettings' does.
        Enabled = enabled;
        if (Enabled && !IsHpConfigured && !IsSurfaceConfigured && !IsSnipeItConfigured)
        {
            throw new DomainException("Fill in HP's, Microsoft's or Snipe-IT's details in full before switching the lookup on.");
        }
    }

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Cut(string value) => value.Length <= MaxTextLength ? value : value[..MaxTextLength];
}
