using Kintsugi.Application.UpgradePaths;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Infrastructure.Vulnerabilities;

/// <summary>Built once per inventory snapshot, from the current public lists. A new title
/// and a new KEV can find one another in either order, with no mapping, external inventory
/// search, or AI call. Only the version evaluator can establish a detection.</summary>
internal sealed class KevApplicationIndex
{
    // A unique package family and an applicable CPE are separate facts. Even
    // the strongest package identifier cannot establish a vulnerable version.
    internal sealed record Result(KevProduct? Product, IReadOnlyCollection<string> Candidates,
        bool Identified = false, bool Independent = false);
    internal readonly record struct Installation(string? Winget, string? Publisher, string? Family, string? Installer)
    {
        public bool ManagesPackages { get; init; }
        public bool RegisteredInstaller { get; init; }
        public bool DisputedFamily { get; init; }
    }
    private sealed class Entry
    {
        public readonly HashSet<KevProduct> Qualified = [];
        public readonly HashSet<KevProduct> Bare = [];
        public readonly HashSet<string> Candidates = [];
    }

    private readonly Dictionary<string, Entry> _names = new(StringComparer.Ordinal);
    private readonly Dictionary<(string, string, Installation), Result> _lookups = [];
    private readonly WingetCatalogue? _directory;

    public KevApplicationIndex(INvdKevIndex index, IReadOnlySet<string> catalogue,
        IEnumerable<(string Id, string? Vendor, string? Product)> names, WingetCatalogue? directory = null)
    {
        _directory = directory;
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

    public Result Search(string subject, string version, Installation install)
    {
        var key = (subject, version, install);
        if (_lookups.TryGetValue(key, out var cached)) return cached;
        return _lookups[key] = Resolve(subject, version, install);
    }

    private static readonly Result Unknown = new(null, []);

    private Result Resolve(string subject, string version, Installation app)
    {
        var publisher = InstalledApplication.IsPlaceholderPublisher(app.Publisher) ? null : Publisher(app.Publisher!);
        var direct = Find(subject, version, app.Winget, publisher);
        if (app == default) return direct;
        if (subject.Any(char.IsControl) || subject.Contains('…') ||
            subject.EndsWith("...", StringComparison.Ordinal)) return Unknown;
        // The reporting agent or the receipt rejected this binding. The linked
        // MSIX identifier cannot independently resolve the same disagreement.
        if (app.DisputedFamily) return new(null, direct.Candidates);

        // The manager's own version is read from its CLI. Require its identifier
        // and a child on this host. A CLI version is not the version of its
        // installer and cannot establish applicability for the parent product.
        if (app.ManagesPackages && app.Winget == null && app.Family == null &&
            string.Equals(app.Installer, subject, StringComparison.OrdinalIgnoreCase) &&
            PackageManagerCatalog.TryGet(subject, out var manager) && manager.OperatingSystem == PlatformBucket.Windows)
            return new(null, direct.Candidates, true, true);

        if (app.Family != null && !WindowsPackageFamily.Matches(subject, version, app.Family))
            return new(null, direct.Candidates);
        if (app.Winget is { } id && id.StartsWith(@"MSIX\", StringComparison.OrdinalIgnoreCase))
        {
            // Older inventories already report the full Windows package name
            // under a linked WinGet manager. It is not a WinGet catalogue id.
            var family = WindowsPackageFamily.FromWinget(subject, version, id);
            if (family == null || (app.Family != null && !app.Family.Equals(family, StringComparison.OrdinalIgnoreCase)))
                return new(null, direct.Candidates);
            app = app with { Family = family, Winget = null };
        }

        var title = Title(subject, version);
        Guid? code = Guid.TryParseExact(app.Installer, "B", out var msi) && msi != Guid.Empty ? msi : null;
        var entry = _directory?.Resolve(app.Winget, code, app.Family);
        if (entry?.Publisher is { } registered && publisher != null &&
            Publisher(registered).Replace(" ", "") != publisher.Replace(" ", ""))
            return new(null, direct.Candidates);

        // Both installer registry views and the directory can repeat a stale
        // display name. Resolve a version disagreement before counting any of them.
        if (code != null && title.Split(' ').Any(word => word != version && word.Contains('.') &&
                word.Split('.').All(part => part.Length > 0 && part.All(char.IsAsciiDigit))))
            return new(null, direct.Candidates, publisher is { Length: >= 2 });

        // Only an exact title, a full package id or an OS-verified family can
        // corroborate a directory entry. A bare MSI GUID is not a product name.
        var corroborated = entry?.Publisher != null && (app.Family != null ||
            title == Key(entry.Name) || title == Key(entry.Id));
        if (app.Family == null && entry != null && !corroborated) return new(null, direct.Candidates);
        if (app.Family == null && direct.Product != null) return direct;
        if (corroborated)
        {
            var canonical = Key(entry!.Name);
            var vendor = Publisher(entry.Publisher!);
            // The package name can identify a candidate when its internal version
            // differs from the public release number. Never substitute that number.
            var related = new HashSet<string>(direct.Candidates);
            void Include(string name)
            {
                if (_names.TryGetValue(name, out var known)) related.UnionWith(known.Candidates);
            }
            Include(canonical);
            Include(Qualify(vendor, canonical));
            Include(Key(entry.Id).Replace('.', ' '));
            if (app.Family == null && canonical == title)
            {
                var exact = Find(subject, version, entry.Id, vendor);
                if (exact.Product != null) return exact;
            }
            return new(null, related, true, true);
        }

        if (app.Family != null)
        {
            // Families also cover built-in components absent from WinGet.
            // Their publisher hash is an identity, never a CPE vendor.
            var labels = new HashSet<string>(direct.Candidates);
            if (_names.TryGetValue(Key(app.Family[..^14]).Replace('.', ' '), out var qualified))
                labels.UnionWith(qualified.Candidates);
            return new(null, labels, true, true);
        }

        // Windows Installer can independently corroborate a machine MSI absent
        // from the public directory. Neither registry view establishes a CPE.
        if (publisher is { Length: >= 2 } && app.RegisteredInstaller && code != null)
            return new(null, direct.Candidates, true, true);

        // One registry view identifies a local installation only.
        if (publisher is { Length: >= 2 } && (code != null ||
            (app.Installer != null && title == Key(app.Installer) && title.StartsWith(publisher + " ", StringComparison.Ordinal))))
            return new(null, direct.Candidates, true);
        return direct;
    }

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
            candidates = candidates.Where(p => Publisher(p.Vendor) == publisher);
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
