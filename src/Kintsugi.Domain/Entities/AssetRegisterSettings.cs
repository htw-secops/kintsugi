using System.Text.RegularExpressions;
using Kintsugi.Domain.Common;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// Singleton configuration for the asset register both ways: where this server pulls each device's asset
/// record from (<see cref="EndpointUrl"/>, read by <c>PullAssetRegisterCommandHandler</c> into
/// <see cref="AssetRecord"/> rows), and who may read host health back (<see cref="HealthAudience"/> and
/// <see cref="HealthCallers"/>, checked by <c>RequireIntegrationCallerAttribute</c>).
/// </summary>
/// <remarks>
/// <para>
/// <strong>No credential is stored here, in either direction.</strong> Each side presents a Google-signed ID token
/// minted for its own Workload Identity service account, as the Outlook signature source does, so every field on
/// this row is an address, an audience or an email and the whole row can go back to the settings page.
/// </para>
/// <para>
/// <strong>The pull's token audience is <see cref="EndpointUrl"/>, never a setting of its own</strong>, for the
/// reason <see cref="OutlookSignatureSourceSettings"/> gives: a free audience would let an administrator mint a token
/// for any other service that trusts Google ID tokens. The inbound <see cref="HealthAudience"/> is a setting because it
/// is what this server <em>accepts</em>, not what it mints.
/// </para>
/// <para>
/// <strong>An empty <see cref="HealthAudience"/> or <see cref="HealthCallers"/> refuses everyone.</strong> Any Google
/// account can mint a token for any audience, so the audience alone proves nothing about who is asking; the caller
/// list does, and there is no "allow any caller" setting.
/// </para>
/// </remarks>
public class AssetRegisterSettings : BaseEntity
{
    public const int MaxUrlLength = 512;
    public const int MaxErrorLength = 1000;

    /// <summary>Service accounts allowed to read host health. A handful in practice; the cap bounds the column.</summary>
    public const int MaxHealthCallers = 20;

    /// <summary>Service accounts allowed to read the Horizon compliance feed. Its own cap, like its own list.</summary>
    public const int MaxHorizonCallers = 20;
    /// <summary>Service accounts allowed to read the known-exploited findings feed. Its own cap, like its own list.</summary>
    public const int MaxKevCallers = 20;

    /// <summary>Service accounts allowed to ask for a host's removal by serial (IP-1257). Its own cap, like its own list.</summary>
    public const int MaxRemovalCallers = 20;

    /// <summary>The longest an email address can be (RFC 5321).</summary>
    public const int MaxEmailLength = 254;

    public const string StatusOk = "ok";
    public const string StatusDisabled = "disabled";
    public const string StatusError = "error";

    private static readonly Regex EmailPattern = new(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.Compiled);

    /// <summary>Whether the hourly pull runs. Off keeps every record already held, as a failed pull does.</summary>
    public bool Enabled { get; private set; }

    /// <summary>The register's feed, an absolute https URL.</summary>
    public string? EndpointUrl { get; private set; }

    /// <summary>The <c>audience</c> the pull's ID token is minted for: <see cref="EndpointUrl"/>, exactly as stored.
    /// Derived, never stored or chosen — see the class remarks.</summary>
    public string? TokenAudience => EndpointUrl;

    /// <summary>The <c>aud</c> a host-health caller's token must carry. Null refuses every caller.</summary>
    public string? HealthAudience { get; private set; }

    /// <summary>The caller emails allowed to read host health, lower-cased, one per line. Empty refuses every caller.</summary>
    public string HealthCallers { get; private set; } = string.Empty;

    /// <summary>The caller emails allowed to read the Horizon compliance feed, lower-cased, one per line. A list of its
    /// own, not <see cref="HealthCallers"/>: host health names every device's last signed-in user and disk encryption, which the
    /// compliance feed does not, so one shared list would let Horizon read host health. Being allowed the one never allows the other. Empty refuses every caller. The audience is
    /// shared (<see cref="HealthAudience"/>); the list is what says who may ask.</summary>
    public string HorizonCallers { get; private set; } = string.Empty;
    /// <summary>The caller emails allowed to read the known-exploited findings feed, lower-cased, one per line. A list of its
    /// own, not <see cref="HealthCallers"/>: which hosts carry an exploitable vulnerability is more sensitive than whether
    /// an agent is installed, so being allowed the one never allows the other. Empty refuses every caller. The audience is
    /// shared (<see cref="HealthAudience"/>); the list is what says who may ask.</summary>
    public string KevCallers { get; private set; } = string.Empty;

    /// <summary>The caller emails allowed to ask Kintsugi to remove a host by serial (IP-1257), lower-cased, one per line.
    /// A list of its own, and the most dangerous one: each listed caller can make Kintsugi uninstall its agent from an
    /// end-user device, where the others only read. So being a host-health, Horizon or KEV caller never allows this, nor
    /// the reverse. Empty refuses every caller. The audience is shared (<see cref="HealthAudience"/>).</summary>
    public string RemovalCallers { get; private set; } = string.Empty;

    public DateTimeOffset? LastPullUtc { get; private set; }

    /// <summary><see cref="StatusOk"/>, <see cref="StatusDisabled"/> or <see cref="StatusError"/>; null until the first pull.</summary>
    public string? LastPullStatus { get; private set; }

    /// <summary>How many records the last successful pull left in place. Unchanged after an error, since the records it
    /// counts are still the ones held.</summary>
    public int? LastPullCount { get; private set; }

    /// <summary>Why the last pull failed, in words fit for the settings page: a status code and which check refused
    /// it, never a token or a device's data.</summary>
    public string? LastError { get; private set; }

    private AssetRegisterSettings()
    {
    }

    public static AssetRegisterSettings Create(
        bool enabled, string? endpointUrl, string? healthAudience, IEnumerable<string>? healthCallers, IEnumerable<string>? horizonCallers = null, IEnumerable<string>? kevCallers = null, IEnumerable<string>? removalCallers = null)
    {
        var settings = new AssetRegisterSettings();
        settings.Apply(enabled, endpointUrl, healthAudience, healthCallers, horizonCallers, kevCallers, removalCallers);
        return settings;
    }

    /// <param name="horizonCallers">Null keeps the stored list, so a settings page that predates the list cannot clear it by
    /// saving; an empty list clears it on purpose.</param>
    /// <param name="kevCallers">The same for the known-exploited findings list.</param>
    /// <param name="removalCallers">The same for the host-removal list.</param>
    public void Update(
        bool enabled, string? endpointUrl, string? healthAudience, IEnumerable<string>? healthCallers, IEnumerable<string>? horizonCallers = null, IEnumerable<string>? kevCallers = null, IEnumerable<string>? removalCallers = null)
    {
        Apply(enabled, endpointUrl, healthAudience, healthCallers, horizonCallers ?? HorizonCallerList, kevCallers ?? KevCallerList, removalCallers ?? RemovalCallerList);
        MarkUpdated();
    }

    public bool IsConfigured => EndpointUrl is not null;

    public IReadOnlyList<string> HealthCallerList => Lines(HealthCallers);

    public IReadOnlyList<string> HorizonCallerList => Lines(HorizonCallers);
    public IReadOnlyList<string> KevCallerList => Lines(KevCallers);
    public IReadOnlyList<string> RemovalCallerList => Lines(RemovalCallers);

    /// <summary>Whether <paramref name="email"/> may read host health. Case-insensitive; an empty list allows nobody.</summary>
    public bool IsHealthCaller(string? email) => IsListed(HealthCallerList, email);

    /// <summary>Whether <paramref name="email"/> may read the Horizon compliance feed. Case-insensitive; an empty list
    /// allows nobody, and being a host-health caller does not count.</summary>
    public bool IsHorizonCaller(string? email) => IsListed(HorizonCallerList, email);
    /// <summary>Whether <paramref name="email"/> may read the known-exploited findings feed. Case-insensitive; an empty list
    /// allows nobody, and being a host-health caller does not count.</summary>
    public bool IsKevCaller(string? email) => IsListed(KevCallerList, email);

    /// <summary>Whether <paramref name="email"/> may ask for a host's removal by serial. Case-insensitive; an empty list
    /// allows nobody, and being a host-health, Horizon or KEV caller does not count.</summary>
    public bool IsRemovalCaller(string? email) => IsListed(RemovalCallerList, email);

    private static IReadOnlyList<string> Lines(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool IsListed(IReadOnlyList<string> list, string? email) =>
        !string.IsNullOrWhiteSpace(email) && list.Contains(email.Trim().ToLowerInvariant(), StringComparer.Ordinal);

    public void RecordPull(string status, int count, DateTimeOffset at)
    {
        if (status is not (StatusOk or StatusDisabled))
        {
            throw new DomainException($"'{status}' is not a successful pull status.");
        }

        LastPullUtc = at;
        LastPullStatus = status;
        LastPullCount = count;
        LastError = null;
        MarkUpdated();
    }

    /// <summary>A pull that changed nothing. <see cref="LastPullCount"/> is left alone.</summary>
    public void RecordPullFailure(string error, DateTimeOffset at)
    {
        LastPullUtc = at;
        LastPullStatus = StatusError;
        LastError = string.IsNullOrWhiteSpace(error)
            ? "The pull failed."
            : (error.Length > MaxErrorLength ? error[..MaxErrorLength] : error);
        MarkUpdated();
    }

    public static bool IsHttpsUrl(string? value) => OutlookSignatureSourceSettings.IsHttpsUrl(value);

    public static bool IsValidEmail(string? value) =>
        value is not null && value.Trim().Length <= MaxEmailLength && EmailPattern.IsMatch(value.Trim());

    /// <summary>One caller list, cleaned: trimmed, lower-cased, de-duplicated, capped, every entry an email address.</summary>
    private static List<string> NormalizeCallers(IEnumerable<string>? callers, int max, string what)
    {
        var list = (callers ?? [])
            .Select(c => c.Trim().ToLowerInvariant())
            .Where(c => c.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (list.Count > max)
        {
            throw new DomainException($"At most {max} {what} callers.");
        }

        if (list.FirstOrDefault(c => !IsValidEmail(c)) is { } bad)
        {
            throw new DomainException($"'{bad}' is not an email address.");
        }

        return list;
    }

    private void Apply(
        bool enabled, string? endpointUrl, string? healthAudience, IEnumerable<string>? healthCallers, IEnumerable<string>? horizonCallers, IEnumerable<string>? kevCallers, IEnumerable<string>? removalCallers)
    {
        var url = Normalize(endpointUrl);
        if (url is not null && (url.Length > MaxUrlLength || !IsHttpsUrl(url)))
        {
            throw new DomainException("The register URL must be an absolute https:// URL: the ID token is sent to it.");
        }

        var audience = Normalize(healthAudience);
        if (audience is not null && audience.Length > MaxUrlLength)
        {
            throw new DomainException($"The host-health audience is longer than {MaxUrlLength} characters.");
        }

        var callers = NormalizeCallers(healthCallers, MaxHealthCallers, "host-health");
        var horizon = NormalizeCallers(horizonCallers, MaxHorizonCallers, "Horizon-compliance");
        var kev = NormalizeCallers(kevCallers, MaxKevCallers, "known-exploited-findings");
        var removal = NormalizeCallers(removalCallers, MaxRemovalCallers, "host-removal");

        EndpointUrl = url;
        HealthAudience = audience;
        HealthCallers = string.Join('\n', callers);
        HorizonCallers = string.Join('\n', horizon);
        KevCallers = string.Join('\n', kev);
        RemovalCallers = string.Join('\n', removal);
        Enabled = enabled;
        if (Enabled && !IsConfigured)
        {
            throw new DomainException("The asset register needs a URL before the pull can be enabled.");
        }
    }

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
