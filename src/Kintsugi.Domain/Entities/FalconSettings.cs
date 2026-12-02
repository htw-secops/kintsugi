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

    /// <summary>The browsers (app keys such as "chrome") an administrator has chosen to let Kintsugi update when a known-exploited
    /// finding names them, comma separated. Empty until someone opts in, so nothing is updated by default. This is the opt-in;
    /// it is not the managed applications list, which names what another tool patches and so what must be left alone.</summary>
    public string BrowserUpdateAppKeys { get; private set; } = "";

    public IReadOnlyList<string> BrowserUpdateApps => BrowserUpdateAppKeys.Length == 0 ? [] : BrowserUpdateAppKeys.Split(',');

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

    /// <summary>Replaces the choice. Keys are trimmed and lower-cased, and each is kept once; the Application layer refuses a key
    /// Kintsugi has no updater for.</summary>
    public void SetBrowserUpdateApps(IEnumerable<string> apps) =>
        BrowserUpdateAppKeys = string.Join(',', apps.Select(a => a.Trim().ToLowerInvariant()).Where(a => a.Length > 0).Distinct().Order());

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

    /// <summary>
    /// Whether <paramref name="uri"/> is one of CrowdStrike's own API hosts: https, the default port, no credentials, and
    /// <c>api.*.crowdstrike.com</c> or <c>.mil</c>. Checked when the address is saved and again every time the server uses it,
    /// because a value saved before this rule existed, or written straight into the database, would otherwise still be used.
    /// </summary>
    public static bool IsCrowdStrikeApi(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        var host = uri.IdnHost.ToLowerInvariant();
        return host.StartsWith("api.", StringComparison.Ordinal)
            && (host.EndsWith(".crowdstrike.com", StringComparison.Ordinal) || host.EndsWith(".crowdstrike.mil", StringComparison.Ordinal));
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

        // The agents run an installer this API names, as root or SYSTEM. An address that is not CrowdStrike's would let whoever
        // runs it choose what the fleet installs, so only CrowdStrike's own API hosts are accepted.
        if (!IsCrowdStrikeApi(uri))
        {
            throw new DomainException("The API base URL must be one of CrowdStrike's API hosts, such as https://api.crowdstrike.com.");
        }

        return url;
    }
}
