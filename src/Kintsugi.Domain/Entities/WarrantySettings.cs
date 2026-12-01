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
/// Secrets are never returned to the settings page (<c>WarrantySettingsDto</c> says only whether each is stored), and
/// a blank secret on save keeps the stored one — the contract <see cref="VantaSettings"/> has.
/// </para>
/// </remarks>
public class WarrantySettings : BaseEntity
{
    public const string SourceHp = "HP";
    public const string SourceMicrosoft = "Microsoft";

    public const int MaxIdLength = 200;
    public const int MaxSecretLength = 512;
    public const int MaxTextLength = 1000;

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

    public static WarrantySettings Create(
        bool enabled, string? hpClientId, string? hpClientSecret,
        string? surfaceTenantId, string? surfaceClientId, string? surfaceClientSecret, string? surfaceSubscriptionKey)
    {
        var settings = new WarrantySettings();
        settings.Apply(enabled, hpClientId, hpClientSecret, surfaceTenantId, surfaceClientId, surfaceClientSecret, surfaceSubscriptionKey);
        return settings;
    }

    public void Update(
        bool enabled, string? hpClientId, string? hpClientSecret,
        string? surfaceTenantId, string? surfaceClientId, string? surfaceClientSecret, string? surfaceSubscriptionKey)
    {
        Apply(enabled, hpClientId, hpClientSecret, surfaceTenantId, surfaceClientId, surfaceClientSecret, surfaceSubscriptionKey);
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
        string? surfaceTenantId, string? surfaceClientId, string? surfaceClientSecret, string? surfaceSubscriptionKey)
    {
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

        // Enabling with neither vendor complete would leave a daily run that does nothing with nobody told, so the
        // invariant lives here as well as in the validator, as VantaSettings' does.
        Enabled = enabled;
        if (Enabled && !IsHpConfigured && !IsSurfaceConfigured)
        {
            throw new DomainException("Fill in HP's or Microsoft's credentials in full before switching the lookup on.");
        }
    }

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Cut(string value) => value.Length <= MaxTextLength ? value : value[..MaxTextLength];
}
