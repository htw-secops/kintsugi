using System.Text.Json;
using System.Text.RegularExpressions;
using Kintsugi.Domain.Common;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// Singleton configuration for this server's one Snipe-IT connection, and for the PC asset sync that writes each Windows
/// host's facts into it (IP-1136, <c>SyncSnipeItAssetsCommandHandler</c>). Off until an administrator saves it, as
/// <see cref="VantaSettings"/> is, and in dry run until one switches dry run off.
/// </summary>
/// <remarks>
/// <para>
/// <strong>One connection, two readers.</strong> The warranty lookup's Snipe-IT fallback used to hold its own address and
/// token on <see cref="WarrantySettings"/>; it reads this row now (migration <c>AddSnipeItSettings</c> copied the stored
/// values across), so a token is rotated in one place. The token belongs to a dedicated Snipe API user whose group can
/// view, create and edit assets and create models and manufacturers, and nothing else (IP-1134).
/// </para>
/// <para>
/// <strong>The field map can only name a custom field.</strong> Each value must look like Snipe's own
/// <c>db_column_name</c> (<c>_snipeit_&lt;slug&gt;_&lt;id&gt;</c>), so no map entry can ever address <c>asset_tag</c>,
/// <c>status_id</c>, <c>rtd_location_id</c> or a checkout: those belong to people and to the other Snipe writers, and the
/// sync never writes them on an existing asset.
/// </para>
/// <para>
/// Secrets are never returned to the settings page (<c>SnipeItSettingsDto</c> says only whether a token is stored), and a
/// blank token on save keeps the stored one, the contract <see cref="VantaSettings"/> and <see cref="WarrantySettings"/>
/// have, but only while the address still names the same server: a new host drops the stored token.
/// </para>
/// </remarks>
public class SnipeItSettings : BaseEntity
{
    public const int MaxUrlLength = 512;
    public const int MaxTokenLength = 4000;
    public const int MaxTabletPatterns = 50;
    public const int MaxTabletPatternLength = 100;
    public const int MaxColumnLength = 191;
    public const int MaxOfficeNetworks = 500;
    public const int MaxLocationNameLength = 191;
    public const int MaxMonitorTagPrefixLength = 30;

    /// <summary>The monitor asset tag prefix: letters, digits, <c>_</c>, <c>.</c> or <c>-</c>, starting with a letter or
    /// digit. The tag and name are <c>&lt;prefix&gt;-&lt;serial&gt;</c> (IP-1137).</summary>
    public static readonly Regex MonitorTagPrefixPattern = new("^[A-Za-z0-9][A-Za-z0-9_.-]*$", RegexOptions.CultureInvariant);

    /// <summary>The NinjaOne script's <c>$TabletModels</c>: a model whose name contains one of these is a tablet,
    /// whatever its battery says. Editable on the settings page.</summary>
    public static readonly IReadOnlyList<string> DefaultTabletPatterns =
    [
        "Surface Pro", "Surface Pro 10 for Business", "Surface Pro 10 with 5G for Business", "Surface Pro 4", "Surface Pro 7",
        "Surface Pro 7+", "Surface Pro 8", "Surface Pro 9",
    ];

    /// <summary>A Snipe custom field's <c>db_column_name</c>. Anything else is refused, so the map can never be used to
    /// write a built-in column (tag, status, location).</summary>
    public static readonly Regex CustomFieldColumn = new("^_snipeit_[a-z0-9_]+$", RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The Snipe-IT server's address, https only: the API token travels to it.</summary>
    public string? Url { get; private set; }

    /// <summary>The Snipe-IT API token. Snipe tokens act as the user who made them.</summary>
    public string? Token { get; private set; }

    /// <summary>Whether the hourly sync runs. The warranty lookup reads the connection whether or not this is on.</summary>
    public bool Enabled { get; private set; }

    /// <summary>Whether a run only plans (on by default). A dry run writes nothing to Snipe and stores the plan instead,
    /// so an administrator can compare it with what NinjaOne wrote before switching writes on.</summary>
    public bool DryRun { get; private set; } = true;

    /// <summary>The change breaker's one-shot override: the next real run writes even if it would change more than
    /// <c>SnipeItSync.BreakerShare</c> of the matched assets. Spent by that run, whatever it does.</summary>
    public bool AllowNextRun { get; private set; }

    /// <summary>Whether this Snipe instance numbers new assets itself (Admin > Settings > Asset tags, auto-increment).
    /// When it does, a new asset is created with no tag; when it does not, the tag is the hostname.</summary>
    public bool AutoIncrementTags { get; private set; }

    /// <summary>The status label a newly created asset gets. Never written to an existing asset.</summary>
    public int? NewAssetStatusId { get; private set; }

    public int? LaptopCategoryId { get; private set; }

    public int? DesktopCategoryId { get; private set; }

    public int? TabletCategoryId { get; private set; }

    /// <summary>The fieldset a newly created model gets, which decides which custom fields its assets have.</summary>
    public int? FieldsetId { get; private set; }

    /// <summary>Kintsugi fact key (<c>SnipeItFacts</c>) → the Snipe custom field's <c>db_column_name</c>, as JSON.</summary>
    public string FieldMapJson { get; private set; } = "{}";

    /// <summary>The tablet model patterns, as a JSON list.</summary>
    public string TabletPatternsJson { get; private set; } = JsonSerializer.Serialize(DefaultTabletPatterns, Json);

    /// <summary>The category a monitor's model is created in, and the one a found serial must already be in: an asset of
    /// any other category holding a monitor's serial is skipped, never overwritten (IP-1137).</summary>
    public int? MonitorCategoryId { get; private set; }

    /// <summary>The fieldset a newly created monitor model gets.</summary>
    public int? MonitorFieldsetId { get; private set; }

    /// <summary>The status label a newly created monitor gets. Never written to an existing monitor.</summary>
    public int? MonitorStatusId { get; private set; }

    /// <summary>The monitor asset tag prefix; no default, because it names an organisation's convention.</summary>
    public string? MonitorTagPrefix { get; private set; }

    /// <summary>The custom field (<c>db_column_name</c>) a monitor's last user is written to. Optional: unset, the user is
    /// not written.</summary>
    public string? MonitorUserColumn { get; private set; }

    /// <summary>Office LAN networks, each to a Snipe location id, as JSON (<see cref="SnipeItOfficeNetwork"/>). Which
    /// office a PC is in is the longest of these holding its LAN address, once its public address has passed the
    /// Printers page's office internet addresses (<c>SnipeItOffice.Place</c>).</summary>
    public string OfficeNetworksJson { get; private set; } = "[]";

    public DateTimeOffset? LastRunUtc { get; private set; }

    /// <summary>The last run's report (<c>SnipeItRunReport</c>) as JSON: counts, skips with reasons, failures, the breaker's
    /// verdict and, capped, the plan. Never a token.</summary>
    public string? LastRunJson { get; private set; }

    private SnipeItSettings()
    {
    }

    public bool IsConnected => Url is not null && Token is not null;

    public IReadOnlyDictionary<string, string> FieldMap =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(FieldMapJson, Json) ?? new Dictionary<string, string>();

    public IReadOnlyList<string> TabletPatterns =>
        JsonSerializer.Deserialize<List<string>>(TabletPatternsJson, Json) ?? [];

    public IReadOnlyList<SnipeItOfficeNetwork> OfficeNetworks =>
        JsonSerializer.Deserialize<List<SnipeItOfficeNetwork>>(OfficeNetworksJson, Json) ?? [];

    /// <summary>Whether monitors can be synced: a category, fieldset, status and tag prefix are set. The user field is
    /// optional.</summary>
    public bool MonitorsConfigured =>
        MonitorCategoryId is not null && MonitorFieldsetId is not null && MonitorStatusId is not null && MonitorTagPrefix is not null;

    /// <summary>Whether <paramref name="value"/> is an absolute https URL with no credentials in it.</summary>
    public static bool IsHttpsUrl(string? value) => WarrantySettings.IsHttpsUrl(value);

    /// <summary>A new row, as a first save makes it. <paramref name="facts"/> is the set of fact keys the map may use
    /// (<c>SnipeItFacts.Keys</c>), passed in because the facts are the Application layer's.</summary>
    public static SnipeItSettings Create(SnipeItSettingsValues values, IReadOnlySet<string> facts)
    {
        var settings = new SnipeItSettings();
        settings.Apply(values, facts);
        return settings;
    }

    /// <summary>The connection alone, as migration <c>AddSnipeItSettings</c> carries it over from
    /// <see cref="WarrantySettings"/>: off, in dry run, nothing mapped.</summary>
    public static SnipeItSettings ConnectionOnly(string? url, string? token)
    {
        var settings = new SnipeItSettings();
        settings.Apply(new SnipeItSettingsValues(url, token, false, true, false, null, null, null, null, null, null, null),
            new HashSet<string>());
        return settings;
    }

    public void Update(SnipeItSettingsValues values, IReadOnlySet<string> facts)
    {
        Apply(values, facts);
        MarkUpdated();
    }

    /// <summary>Arms the breaker's one-shot override for the next real run.</summary>
    public void AllowNextRunOnce()
    {
        AllowNextRun = true;
        MarkUpdated();
    }

    /// <summary>Spends the one-shot override. Called by every real (not dry) run, so "once" means the next run.</summary>
    public void SpendAllowNextRun()
    {
        if (AllowNextRun)
        {
            AllowNextRun = false;
            MarkUpdated();
        }
    }

    public void RecordRun(DateTimeOffset at, string reportJson)
    {
        LastRunUtc = at;
        LastRunJson = reportJson;
        MarkUpdated();
    }

    private void Apply(SnipeItSettingsValues v, IReadOnlySet<string> facts)
    {
        var url = Normalize(v.Url);
        if (url is not null && (url.Length > MaxUrlLength || !IsHttpsUrl(url)))
        {
            throw new DomainException("The Snipe-IT address must be an absolute https:// URL: the API token is sent to it.");
        }

        var token = Normalize(v.Token);
        if (token is not null && token.Length > MaxTokenLength)
        {
            throw new DomainException("That Snipe-IT token is too long.");
        }

        foreach (var (id, name) in new[]
                 {
                     (v.NewAssetStatusId, "status"), (v.LaptopCategoryId, "laptop category"),
                     (v.DesktopCategoryId, "desktop category"), (v.TabletCategoryId, "tablet category"), (v.FieldsetId, "fieldset"),
                     (v.MonitorCategoryId, "monitor category"), (v.MonitorFieldsetId, "monitor fieldset"),
                     (v.MonitorStatusId, "monitor status"),
                 })
        {
            if (id is <= 0)
            {
                throw new DomainException($"The {name} must be a Snipe-IT id, a whole number above zero.");
            }
        }

        var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (fact, rawColumn) in v.FieldMap ?? new Dictionary<string, string>())
        {
            var column = rawColumn?.Trim();
            if (string.IsNullOrEmpty(column))
            {
                continue;
            }

            if (!facts.Contains(fact))
            {
                throw new DomainException($"'{fact}' is not a fact this server can send to Snipe-IT.");
            }

            if (column.Length > MaxColumnLength || !CustomFieldColumn.IsMatch(column))
            {
                throw new DomainException(
                    $"'{column}' is not a Snipe-IT custom field column. Pick the field from the list: its db_column_name starts with _snipeit_.");
            }

            if (map.ContainsValue(column))
            {
                throw new DomainException($"Two facts are mapped to {column}. Each Snipe-IT field takes one fact.");
            }

            map[fact] = column;
        }

        var patterns = (v.TabletPatterns ?? DefaultTabletPatterns)
            .Select(p => p?.Trim())
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (patterns.Count > MaxTabletPatterns || patterns.Any(p => p!.Length > MaxTabletPatternLength))
        {
            throw new DomainException(
                $"Keep the tablet patterns to {MaxTabletPatterns}, each up to {MaxTabletPatternLength} characters.");
        }

        var prefix = Normalize(v.MonitorTagPrefix);
        if (prefix is not null && (prefix.Length > MaxMonitorTagPrefixLength || !MonitorTagPrefixPattern.IsMatch(prefix)))
        {
            throw new DomainException(
                $"The monitor tag prefix is up to {MaxMonitorTagPrefixLength} letters, digits, '.', '_' or '-', starting with a letter or digit.");
        }

        var userColumn = Normalize(v.MonitorUserColumn);
        if (userColumn is not null && (userColumn.Length > MaxColumnLength || !CustomFieldColumn.IsMatch(userColumn)))
        {
            throw new DomainException(
                $"'{userColumn}' is not a Snipe-IT custom field column. Pick the monitor's user field from the list: its db_column_name starts with _snipeit_.");
        }

        var networks = NormaliseOfficeNetworks(v.OfficeNetworks ?? []);

        // A blank token keeps the stored one only for the same Snipe. The stored token was given for the old address, and
        // keeping it would send it to whatever address was typed next (AuditSettings drops its secret when the provider
        // changes for the same reason); the page says so beside the token box.
        var sameSnipe = Url is null || SameAuthority(Url, url);
        Url = url;
        Token = token ?? (sameSnipe ? Token : null);
        DryRun = v.DryRun;
        AutoIncrementTags = v.AutoIncrementTags;
        NewAssetStatusId = v.NewAssetStatusId;
        LaptopCategoryId = v.LaptopCategoryId;
        DesktopCategoryId = v.DesktopCategoryId;
        TabletCategoryId = v.TabletCategoryId;
        FieldsetId = v.FieldsetId;
        FieldMapJson = JsonSerializer.Serialize(map, Json);
        TabletPatternsJson = JsonSerializer.Serialize(patterns, Json);
        MonitorCategoryId = v.MonitorCategoryId;
        MonitorFieldsetId = v.MonitorFieldsetId;
        MonitorStatusId = v.MonitorStatusId;
        MonitorTagPrefix = prefix;
        MonitorUserColumn = userColumn;
        OfficeNetworksJson = JsonSerializer.Serialize(networks, Json);

        // A sync switched on with nowhere to send it would run hourly and do nothing with nobody told, so the invariant
        // lives here as well as in the validator, as VantaSettings' does.
        Enabled = v.Enabled;
        if (Enabled && !IsConnected)
        {
            throw new DomainException("Fill in the Snipe-IT address and API token before switching the sync on.");
        }
    }

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>Each network as <see cref="Printer.NormaliseNetwork"/> stores one (through
    /// <see cref="SnipeItOfficeNetworkParser.Normalise"/>, which refuses an address short of its dots), each to a location id above zero, no
    /// network twice, sorted by address so a save that only reorders changes nothing.</summary>
    private static List<SnipeItOfficeNetwork> NormaliseOfficeNetworks(IEnumerable<SnipeItOfficeNetwork> networks)
    {
        var list = new List<SnipeItOfficeNetwork>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in networks)
        {
            var network = SnipeItOfficeNetworkParser.Normalise(entry.Network ?? string.Empty);
            if (entry.LocationId <= 0)
            {
                throw new DomainException($"{network}: the Snipe-IT location must be an id, a whole number above zero.");
            }

            if (!seen.Add(network))
            {
                throw new DomainException($"{network} is listed twice. Each office network goes to one Snipe-IT location.");
            }

            var name = Normalize(entry.LocationName);
            list.Add(new SnipeItOfficeNetwork(network, entry.LocationId,
                name is null ? null : name.Length > MaxLocationNameLength ? name[..MaxLocationNameLength] : name));
        }

        if (list.Count > MaxOfficeNetworks)
        {
            throw new DomainException($"At most {MaxOfficeNetworks} office networks.");
        }

        return list.OrderBy(n => SnipeItOfficeNetwork.SortKey(n.Network)).ToList();
    }

    /// <summary>Whether two addresses reach the same server: scheme, host and port, ignoring case and the path.</summary>
    private static bool SameAuthority(string stored, string? next) =>
        next is not null
        && Uri.TryCreate(stored, UriKind.Absolute, out var a)
        && Uri.TryCreate(next, UriKind.Absolute, out var b)
        && string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.IdnHost, b.IdnHost, StringComparison.OrdinalIgnoreCase)
        && a.Port == b.Port;
}

/// <summary>What an administrator saves on Settings > Snipe-IT. A null or blank <see cref="Token"/> keeps the stored one;
/// a null <see cref="TabletPatterns"/> means the defaults.</summary>
public sealed record SnipeItSettingsValues(
    string? Url,
    string? Token,
    bool Enabled,
    bool DryRun,
    bool AutoIncrementTags,
    int? NewAssetStatusId,
    int? LaptopCategoryId,
    int? DesktopCategoryId,
    int? TabletCategoryId,
    int? FieldsetId,
    IReadOnlyDictionary<string, string>? FieldMap,
    IReadOnlyList<string>? TabletPatterns,
    int? MonitorCategoryId = null,
    int? MonitorFieldsetId = null,
    int? MonitorStatusId = null,
    string? MonitorTagPrefix = null,
    string? MonitorUserColumn = null,
    IReadOnlyList<SnipeItOfficeNetwork>? OfficeNetworks = null);
