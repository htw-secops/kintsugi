using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Kintsugi.Infrastructure.Vulnerabilities;

/// <summary>One immutable generation of package identities. No latest versions,
/// download URLs, upgrade instructions or inventory are part of this index.</summary>
public sealed class WingetCatalogue
{
    internal sealed record Package(string Id, string Name, string? Publisher);
    private readonly Dictionary<string, Package> _ids = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, Package?> _msi = [];
    private readonly Dictionary<string, Package?> _families = new(StringComparer.OrdinalIgnoreCase);

    internal static readonly TimeSpan MaximumAge = TimeSpan.FromDays(3);
    public DateTimeOffset PublishedUtc { get; }
    public int PackageCount => _ids.Count;
    internal WingetCatalogue(DateTimeOffset published) => PublishedUtc = published;

    internal void Add(Package package, IEnumerable<Guid> codes, IEnumerable<string> families)
    {
        _ids.Add(package.Id, package);
        // Shared keys cannot disambiguate a channel or edition. Never take the
        // last release in the directory, even if one installation is more common.
        foreach (var code in codes)
            if (!_msi.TryAdd(code, package) && _msi[code] != package) _msi[code] = null;
        foreach (var family in families)
            if (!_families.TryAdd(family, package) && _families[family] != package) _families[family] = null;
    }

    internal Package? Resolve(string? linkedId, Guid? code, string? family)
    {
        var linked = linkedId == null ? null : _ids.GetValueOrDefault(linkedId);
        var installer = code.HasValue ? _msi.GetValueOrDefault(code.Value) : null;
        var signed = family == null ? null : _families.GetValueOrDefault(family);
        var result = linked ?? installer ?? signed;
        if ((linkedId != null && linked != result) || (code.HasValue && installer != result) ||
            (family != null && signed != result)) return null;
        return result;
    }

    internal static WingetCatalogue Load(string path, DateTimeOffset now, CancellationToken ct)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private,
            Pooling = false, DefaultTimeout = 3
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA query_only=ON; PRAGMA temp_store=MEMORY;";
        command.ExecuteNonQuery();
        void Read(string query, int cap, Action<SqliteDataReader> accept)
        {
            ct.ThrowIfCancellationRequested();
            command.CommandText = query;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (--cap < 0) throw new InvalidDataException("WinGet directory is outside the expected bounds.");
                if ((cap & 255) == 0) ct.ThrowIfCancellationRequested();
                accept(reader);
            }
        }
        var tables = new HashSet<string> { "metadata", "packages", "norm_publishers2", "productcodes2", "pfns2" };
        Read("SELECT name FROM pragma_table_list WHERE schema = 'main' AND type = 'table'", 128, r => tables.Remove(r.GetString(0)));
        if (tables.Count != 0) throw new InvalidDataException("Unexpected WinGet database structure.");
        var metadata = new Dictionary<string, string>();
        Read("SELECT name, value FROM metadata", 64, r => metadata.Add(r.GetString(0), r.GetString(1)));
        if (metadata["majorVersion"] != "2" || metadata["minorVersion"] != "1" ||
            !long.TryParse(metadata["lastwritetime"], NumberStyles.None, CultureInfo.InvariantCulture, out var timestamp))
            throw new InvalidDataException("Unsupported WinGet catalogue format.");
        var published = DateTimeOffset.FromUnixTimeSeconds(timestamp);
        if (published > now || now - published >= MaximumAge) throw new InvalidDataException("WinGet catalogue is outside the freshness window.");

        var rows = new Dictionary<long, (string Id, string Name)>();
        var publishers = new Dictionary<long, string?>();
        var codes = new Dictionary<long, List<Guid>>();
        var families = new Dictionary<long, List<string>>();
        Read("SELECT rowid, id, name FROM packages", 50000, r =>
        {
            var id = r.GetString(1);
            var name = r.GetString(2);
            if (id.Length is 0 or > 255 || name.Length is 0 or > 255 || id.Any(char.IsControl) || name.Any(char.IsControl))
                throw new InvalidDataException("Invalid WinGet identity.");
            rows.Add(r.GetInt64(0), (id, name));
        });
        if (rows.Count < 1000) throw new InvalidDataException("Incomplete WinGet directory.");
        Read("SELECT package, norm_publisher FROM norm_publishers2", 100000, r =>
        {
            var key = r.GetInt64(0);
            var publisher = r.GetString(1);
            if (!publishers.TryAdd(key, publisher) || string.IsNullOrWhiteSpace(publisher) || publisher.Length > 128)
                publishers[key] = null;
        });
        Read("SELECT package, productcode FROM productcodes2", 400000, r =>
        {
            if (!Guid.TryParseExact(r.GetString(1), "B", out var code) || code == Guid.Empty) return;
            var key = r.GetInt64(0);
            if (!codes.TryGetValue(key, out var list)) codes[key] = list = [];
            list.Add(code);
        });
        Read("SELECT package, pfn FROM pfns2", 10000, r =>
        {
            var key = r.GetInt64(0);
            if (!families.TryGetValue(key, out var list)) families[key] = list = [];
            list.Add(r.GetString(1));
        });
        if (codes.Count == 0 || families.Count == 0 || publishers.Count == 0 ||
            codes.Keys.Concat(families.Keys).Concat(publishers.Keys).Any(id => !rows.ContainsKey(id)))
            throw new InvalidDataException("Incomplete WinGet package relationships.");
        var catalogue = new WingetCatalogue(published);
        foreach (var (id, entry) in rows)
            catalogue.Add(new(entry.Id, entry.Name, publishers.GetValueOrDefault(id)),
                codes.GetValueOrDefault(id) ?? [], families.GetValueOrDefault(id) ?? []);
        ct.ThrowIfCancellationRequested();
        return catalogue;
    }
}
