using Kintsugi.Domain.Common;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// Singleton configuration for reading CrowdStrike Falcon's open known-exploited findings, and how the last
/// sync went. Modelled on <see cref="VantaSettings"/>: one row, a blank secret means "keep the stored one",
/// and the secret is never returned to a browser.
/// </summary>
/// <remarks>
/// The API client behind <see cref="ClientId"/> needs "Hosts: Read" (the install check), "Sensor Download: Read" (the sensor
/// installer) and, when tagging is on, "Hosts: Write". Kintsugi stopped reading findings on 16 Dec, so "Vulnerabilities: Read" is
/// no longer needed (see src/CLAUDE.md). Nothing may capture these values at construction: an administrator can rotate the
/// secret while the process runs (see <c>VantaSettingsProvider</c> for the same rule).
/// </remarks>
public class FalconSettings : BaseEntity
{
    public const string DefaultApiBaseUrl = "https://api.crowdstrike.com";

    /// <summary>CrowdStrike can take hours to close a finding after a reboot. Too short a wait floods the mismatch list
    /// with false alarms, so the default is two days.</summary>
    public const int DefaultGraceHours = 48;

    /// <summary>The sync runs hourly; findings last read longer ago than this are not called current by the integration feed.</summary>
    public static readonly TimeSpan MaxSyncAge = TimeSpan.FromHours(3);

    public const int MaxErrorLength = 1000;
    public const string AddressRequired = "Choose your CrowdStrike cloud region: enter the API address, for example https://api.us-2.crowdstrike.com (US-1, US-2, EU-1 or US-GOV-1).";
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

    /// <summary>When the last sync <em>ran</em>, whether it worked or not (<see cref="LastSyncStatus"/> says which).</summary>
    public DateTimeOffset? LastSyncUtc { get; private set; }

    /// <summary>When Falcon was last read successfully. Unlike <see cref="LastSyncUtc"/> a failed sync leaves it alone, so it
    /// says how old the held findings are. Null until a sync has worked (and for a row from before this was kept, until the
    /// next one).</summary>
    public DateTimeOffset? LastSuccessUtc { get; private set; }
    public string? LastSyncStatus { get; private set; }
    public int? LastSyncFindings { get; private set; }
    public int? LastSyncUnmatched { get; private set; }
    public int? LastSyncStale { get; private set; }

    /// <summary>How many devices the last good device-list pull held (IP-1320). Null until one has worked.</summary>
    public int? LastSyncDevices { get; private set; }
    public string? LastError { get; private set; }

    /// <summary>When <see cref="LastError"/> was recorded. Null when there is no error.</summary>
    public DateTimeOffset? LastErrorUtc { get; private set; }

    /// <summary>When any Falcon call (token, installer list, download, device lookup, tag) last worked. Null until one has.</summary>
    public DateTimeOffset? LastConnectedUtc { get; private set; }

    /// <summary>Background install passes in a row that failed to reach Falcon. Back to 0 by a pass that worked.</summary>
    public int FailedPasses { get; private set; }

    /// <summary>True once the "cannot reach CrowdStrike" alert went out for the current run of failures, so it is raised once
    /// and not again until a pass has worked.</summary>
    public bool ConnectionAlertSent { get; private set; }

    /// <summary>Failed passes in a row before the alert is raised.</summary>
    public const int AlertAfterFailedPasses = 3;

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

    /// <summary>Whether the held findings were read successfully and recently: set up, the last sync worked, and it was less than
    /// <see cref="MaxSyncAge"/> ago.</summary>
    public bool IsCurrent(DateTimeOffset now) =>
        Enabled && IsConfigured && LastSyncStatus == StatusOk && LastSuccessUtc is { } at && now - at <= MaxSyncAge;

    public void RecordSync(int findings, int unmatched, int stale, DateTimeOffset at)
    {
        LastSyncUtc = at;
        LastSuccessUtc = at;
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

    /// <summary>Any successful Falcon call: the stored error is stale from here on.</summary>
    public void RecordConnected(DateTimeOffset at)
    {
        LastConnectedUtc = at;
        LastError = null;
        LastErrorUtc = null;
        MarkUpdated();
    }

    /// <summary>A Falcon call that failed. The text is an <c>ExternalServiceException</c> message, which holds no secret.</summary>
    public void RecordConnectionError(string error, DateTimeOffset at)
    {
        LastError = string.IsNullOrWhiteSpace(error) ? "Falcon could not be reached." : (error.Length > MaxErrorLength ? error[..MaxErrorLength] : error);
        LastErrorUtc = at;
        MarkUpdated();
    }

    /// <summary>One background pass that failed to reach Falcon. True when the alert is due: the run of failures has reached
    /// <see cref="AlertAfterFailedPasses"/> and the alert has not gone out for it. The caller posts it, then calls
    /// <see cref="MarkConnectionAlertSent"/>, so a post that failed is tried again on the next pass.</summary>
    public bool RecordFailedPass()
    {
        FailedPasses++;
        MarkUpdated();
        return FailedPasses >= AlertAfterFailedPasses && !ConnectionAlertSent;
    }

    public void MarkConnectionAlertSent()
    {
        ConnectionAlertSent = true;
        MarkUpdated();
    }

    /// <summary>One background pass that reached Falcon: the run of failures is over and the alert can be raised again.</summary>
    public void RecordGoodPass()
    {
        if (FailedPasses == 0 && !ConnectionAlertSent)
        {
            return;
        }

        FailedPasses = 0;
        ConnectionAlertSent = false;
        MarkUpdated();
    }

    /// <summary>The hourly device-list pull worked (IP-1320, "Coverage: CrowdStrike and Snipe-IT against Kintsugi" in
    /// src/CLAUDE.md). Writes the fields the removed findings sync left without a writer, so they now describe this pull.</summary>
    public void RecordDevicePull(int devices, DateTimeOffset at)
    {
        LastSyncUtc = at;
        LastSuccessUtc = at;
        LastSyncStatus = StatusOk;
        LastSyncDevices = devices;
        // A pull is a Falcon call too (IP-1338): the stored connection error and its time go together.
        LastError = null;
        LastErrorUtc = null;
        LastConnectedUtc = at;
        MarkUpdated();
    }

    /// <summary>A pull that failed changes nothing else: the device rows already held stay.</summary>
    public void RecordDevicePullFailure(string error, DateTimeOffset at)
    {
        LastSyncUtc = at;
        LastSyncStatus = StatusError;
        LastError = string.IsNullOrWhiteSpace(error) ? "The device list pull failed." : (error.Length > MaxErrorLength ? error[..MaxErrorLength] : error);
        LastErrorUtc = at;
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

        // Required once the integration is on, so a blank row can still be switched off or saved. A blank address used to mean US-1. A tenant on another cloud then got a redirect and nothing said why, so the region is chosen.
        if (enabled && IsConfigured && ApiBaseUrl is null)
        {
            throw new DomainException(AddressRequired);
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
