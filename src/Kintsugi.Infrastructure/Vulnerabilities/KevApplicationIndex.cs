using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Infrastructure.Vulnerabilities;

/// <summary>Built once per inventory snapshot, from the current public lists. A new title
/// and a new KEV can find one another in either order, with no mapping, external inventory
/// search, or AI call. Only the version evaluator can establish a detection.</summary>
internal sealed class KevApplicationIndex
{
    internal sealed record Result(KevProduct? Product, IReadOnlyCollection<string> Candidates);
    private sealed class Entry
    {
        public readonly HashSet<KevProduct> Qualified = [];
        public readonly HashSet<KevProduct> Bare = [];
        public readonly HashSet<string> Candidates = [];
    }

    private readonly Dictionary<string, Entry> _names = new(StringComparer.Ordinal);
    private readonly Dictionary<(string, string, string?, string?), Result> _lookups = [];

    public KevApplicationIndex(INvdKevIndex index, IReadOnlySet<string> catalogue,
        IEnumerable<(string Id, string? Vendor, string? Product)> names)
    {
        Entry Get(string key)
        {
            if (!_names.TryGetValue(key, out var e)) _names.Add(key, e = new());
            return e;
        }

        foreach (var (product, cve) in index.ApplicationRules)
        {
            if (product.Part != "a" || !catalogue.Contains(cve) || index.Unresolved.Contains(cve)) continue;
            var vendor = Key(product.Vendor);
            var title = Key(product.Product);
            if (vendor.Length == 0 || title.Length == 0) continue;
            var bare = Get(title);
            bare.Bare.Add(product);
            bare.Candidates.Add(cve);
            var full = Get(Qualify(vendor, title));
            full.Qualified.Add(product);
            full.Candidates.Add(cve);
        }

        // CISA names can describe whole families and are sometimes available days
        // before a CPE. They are useful leads, never a substitute for a version rule.
        foreach (var (id, vendor, product) in names)
        {
            if (string.IsNullOrWhiteSpace(product) || !catalogue.Contains(id)) continue;
            var title = Key(product);
            Get(title).Candidates.Add(id);
            if (!string.IsNullOrWhiteSpace(vendor)) Get(Qualify(Key(vendor), title)).Candidates.Add(id);
        }
    }

    // Preserve punctuation, word boundaries and edition/channel names. "C", "C++",
    // "App", "App Server" and "App Beta" are different products.
    private static string Key(string name) =>
        string.Join(' ', name.ToLowerInvariant().Split([' ', '_'], StringSplitOptions.RemoveEmptyEntries));

    private static string Qualify(string vendor, string name) =>
        name.StartsWith(vendor + " ", StringComparison.Ordinal) ? name : vendor + " " + name;

    private static string Title(string subject, string version)
    {
        var title = Key(subject);
        foreach (var suffix in Architecture)
            if (title.EndsWith(suffix, StringComparison.Ordinal))
            {
                title = title[..^suffix.Length];
                break;
            }
        // Only remove an exact independently reported dotted version. Product years,
        // build suffixes and conflicting uninstall strings stay part of the identity.
        if (version.Contains('.') && version.All(c => char.IsAsciiDigit(c) || c == '.') &&
            title.EndsWith(" " + version, StringComparison.Ordinal))
        {
            title = title[..^(version.Length + 1)];
            if (title.EndsWith(" version", StringComparison.Ordinal)) title = title[..^8];
        }
        return title;
    }

    private static readonly string[] Architecture =
        [" (x86)", " (x64)", " (arm64)", " (32-bit)", " (64-bit)", " (32-bit x86)", " (64-bit x64)"];

    private static string Publisher(string name)
    {
        var key = Key(name).TrimEnd('.');
        foreach (var suffix in LegalSuffixes)
            if (key.EndsWith(suffix, StringComparison.Ordinal))
                return key[..^suffix.Length].TrimEnd(',');
        return key;
    }

    private static readonly string[] LegalSuffixes = [" corporation", " incorporated", " inc", " llc", " ltd", " limited"];

    public Result Search(string subject, string version, string? package, string? publisher)
    {
        var key = (subject, version, package, publisher);
        if (_lookups.TryGetValue(key, out var cached)) return cached;
        return _lookups[key] = Find(subject, version, package, publisher);
    }

    private static readonly Result Unknown = new(null, []);

    private Result Find(string subject, string version, string? package, string? publisher)
    {
        if (subject.Any(char.IsControl)) return Unknown;
        var title = Title(subject, version);
        if (!_names.TryGetValue(title, out var names)) return Unknown;
        if ((package == null && publisher == null &&
                (names.Qualified.Count != 1 || names.Bare.Except(names.Qualified).Any())) ||
            !version.Contains('.') ||
            version.Split('.').Any(p => p.Length == 0 || !p.All(char.IsAsciiDigit)))
            return new(null, names.Candidates);

        // A bare name can denote an unrelated product. Accept it only when an
        // independent package identity binds the vendor AND the exact same title.
        // Dotted WinGet IDs come from the linked package manager, never MSI keys.
        var candidates = package != null || publisher != null
            ? names.Qualified.Concat(names.Bare).Distinct() : names.Qualified.AsEnumerable();
        if (publisher != null)
        {
            var vendor = Publisher(publisher);
            candidates = candidates.Where(p => Publisher(p.Vendor) == vendor);
        }
        if (package != null)
        {
            static string PackageId(KevProduct p) =>
                $"{Key(p.Vendor).Replace(" ", "")}.{Key(p.Product).Replace(" ", "")}";
            candidates = candidates.Where(p =>
                string.Equals(package, PackageId(p), StringComparison.OrdinalIgnoreCase));
        }
        var matches = candidates.Take(2).ToArray();
        if (matches.Length != 1 || CpeComponentIdentity.IsConflict(CpeSubjectKind.Application, subject,
            matches[0].Vendor, matches[0].Product)) return new(null, names.Candidates);
        return new(matches[0], names.Candidates);
    }
}
