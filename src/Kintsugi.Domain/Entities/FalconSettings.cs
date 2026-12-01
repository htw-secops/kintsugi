using Kintsugi.Domain.Common;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// Singleton configuration for reading CrowdStrike Falcon's open known-exploited findings, and how the last
/// sync went. Modelled on <see cref="VantaSettings"/>: one row, a blank secret means "keep the stored one",
/// and the secret is never returned to a browser.
/// </summary>
/// <remarks>
/// The API client behind <see cref="ClientId"/> needs only the read scopes "Vulnerabilities: Read" (Spotlight)
/// and "Hosts: Read". Nothing may capture these values at construction: an administrator can rotate the
/// secret while the process runs (see <c>VantaSettingsProvider</c> for the same rule).
/// </remarks>
public class FalconSettings : BaseEntity
{
    public const string DefaultApiBaseUrl = "https://api.crowdstrike.com";

    /// <summary>CrowdStrike can take hours to close a finding after a reboot. Too short a wait floods the mismatch list
    /// with false alarms, so the default is two days.</summary>
    public const int DefaultGraceHours = 48;

    public const int MaxErrorLength = 1000;
    public const string StatusOk = "ok";
    public const string StatusError = "error";

    public bool Enabled { get; private set; }
    public string? ClientId { get; private set; }
    public string? ClientSecret { get; private set; }
    public string? ApiBaseUrl { get; private set; }
    public int GraceHours { get; private set; } = DefaultGraceHours;

    public DateTimeOffset? LastSyncUtc { get; private set; }
    public string? LastSyncStatus { get; private set; }
    public int? LastSyncFindings { get; private set; }
    public int? LastSyncUnmatched { get; private set; }
    public int? LastSyncStale { get; private set; }
    public string? LastError { get; private set; }

    private FalconSettings()
    {
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);

    public static FalconSettings Create(bool enabled, string? clientId, string? clientSecret, string? apiBaseUrl, int? graceHours)
    {
        var settings = new FalconSettings();
        settings.Apply(enabled, clientId, clientSecret, apiBaseUrl, graceHours);
        return settings;
    }

    public void Update(bool enabled, string? clientId, string? clientSecret, string? apiBaseUrl, int? graceHours)
    {
        Apply(enabled, clientId, clientSecret, apiBaseUrl, graceHours);
        MarkUpdated();
    }

    public void ClearClientSecret()
    {
        ClientSecret = null;
        MarkUpdated();
    }

    public void RecordSync(int findings, int unmatched, int stale, DateTimeOffset at)
    {
        LastSyncUtc = at;
        LastSyncStatus = StatusOk;
        LastSyncFindings = findings;
        LastSyncUnmatched = unmatched;
        LastSyncStale = stale;
        LastError = null;
        MarkUpdated();
    }

    /// <summary>A sync that failed changes nothing else: the findings already held stay, so patching goes on.</summary>
    public void RecordSyncFailure(string error, DateTimeOffset at)
    {
        LastSyncUtc = at;
        LastSyncStatus = StatusError;
        LastError = string.IsNullOrWhiteSpace(error) ? "The sync failed." : (error.Length > MaxErrorLength ? error[..MaxErrorLength] : error);
        MarkUpdated();
    }

    private void Apply(bool enabled, string? clientId, string? clientSecret, string? apiBaseUrl, int? graceHours)
    {
        var newUrl = NormalizeUrl(apiBaseUrl);
        // The secret is sent to the API address, so a stored one must never follow a changed address: it was given for the
        // old one. Re-entering it with the new address is what says it is meant for it.
        var addressChanged = !string.Equals(newUrl ?? DefaultApiBaseUrl, ApiBaseUrl ?? DefaultApiBaseUrl, StringComparison.OrdinalIgnoreCase);
        ClientSecret = !string.IsNullOrWhiteSpace(clientSecret) ? clientSecret.Trim() : addressChanged ? null : ClientSecret;
        ClientId = string.IsNullOrWhiteSpace(clientId) ? null : clientId.Trim();
        ApiBaseUrl = newUrl;

        if (graceHours is not null)
        {
            if (graceHours < 1 || graceHours > 336)
            {
                throw new DomainException("The grace period must be between 1 and 336 hours.");
            }

            GraceHours = graceHours.Value;
        }

        Enabled = enabled;
        if (Enabled && !IsConfigured)
        {
            throw new DomainException("The Falcon integration needs a client ID and a client secret before it can be enabled.");
        }
    }

    private static string? NormalizeUrl(string? value)
    {
        var url = string.IsNullOrWhiteSpace(value) ? null : value.Trim().TrimEnd('/');
        if (url is null)
        {
            return null;
        }

        // The secret is sent to this address, so it must be https and carry no credentials of its own.
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new DomainException("The API base URL must be an absolute https:// URL.");
        }

        return url;
    }
}
