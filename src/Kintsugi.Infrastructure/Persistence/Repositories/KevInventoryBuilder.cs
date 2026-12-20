using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Infrastructure.Vulnerabilities;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

internal sealed record KevPrior(Guid HostId, string Cve, string? Product, string? Source, KevProductEvidence? Evidence = null,
    DateTimeOffset? FirstSeen = null, DateTimeOffset? LastSeen = null)
{
    public bool IsPackage => KevProductEvidence.IsPackageSource(Source);
}
internal sealed record KevAssessment(Guid MappingId, string Version, DateTimeOffset? Assessed,
    DateTimeOffset? Checked, bool Failed);
internal sealed record KevProof(Guid MappingId, string Version, string Cve, DateTimeOffset? ProvenAt);
internal sealed record KevHost(Guid Id, string Serial, string? Os, string? OsId, string? OsVersion, SoftwareInventoryReceipt? Receipt,
    DateTimeOffset? RegistrationUtc = null, DateTimeOffset? BootUtc = null, DateTimeOffset? NoUpdatesScanUtc = null,
    DateTimeOffset? LastFrameworkOfferUtc = null)
{
    public string? Archive => OsvEcosystem.UbuntuArchiveFor(OsId, OsVersion);
    public string? Ecosystem => OsvEcosystem.ForPackage(OsId, OsVersion, Archive);
    public string? Platform => (!string.IsNullOrWhiteSpace(OsId) ? "linux" :
        Kintsugi.Application.UpgradePaths.PlatformBucket.From(Os).ToLowerInvariant()) switch
    {
        "windows" => "windows", "linux" => "linux", "macos" => "macos", _ => null
    };
}

/// <summary>One database snapshot and one immutable publisher generation. Never use application
/// counts as device counts, and never let an unrelated clean product clear an unknown one.</summary>
internal sealed partial class KevInventoryBuilder
{
    private readonly DateTimeOffset _now;
    private readonly DateTimeOffset _cutoff;
    private readonly DateTimeOffset _catalogueUtc;
    private readonly string? _catalogueVersion;
    private readonly IReadOnlySet<string> _catalogue;
    private readonly IReadOnlySet<string> _microsoft;
    private readonly INvdKevIndex? _nvd;
    private readonly KevApplicationIndex? _applicationIndex;
    private readonly WindowsKevEvidence? _windows;
    private readonly OfficeKevEvidence? _office;
    private readonly DateTimeOffset? _advisoryUtc;
    private readonly IReadOnlyDictionary<Guid, string> _devices;
    private readonly ILookup<Guid, KevPrior> _prior;
    private readonly Dictionary<(CpeSubjectKind, string), CpeMapping> _mappings;
    private readonly Dictionary<(Guid, string), CveNotAffected> _overrides;
    private readonly Dictionary<(Guid, string), KevAssessment> _assessments;
    private readonly ILookup<(Guid, string), KevProof> _proofs;
    private readonly Dictionary<(KevProduct, string, string?), IReadOnlyDictionary<string, bool?>> _versions = [];
    private readonly Dictionary<(string, string, bool?), IReadOnlyList<WindowsKevDecision>> _builds = [];
    private readonly HashSet<Guid> _assessed = [], _missing = [], _pending = [], _stale = [], _failed = [], _unsupported = [];
    private readonly HashSet<Guid> _appsCurrent = [], _osCurrent = [];
    private readonly HashSet<Guid> _corroborated = [];
    private readonly Dictionary<(Guid Host, string Name, string Version, bool User), string> _families = [];
    private readonly Dictionary<Guid, IReadOnlyList<WindowsPackageFamily>> _signedUserCopies = [];
    private readonly HashSet<(Guid Host, string Name)> _disputedFamilies = [];
    private readonly HashSet<(Guid Host, Guid Code)> _registeredInstallers = [];
    private readonly HashSet<string> _unmapped = [], _suggested = [], _unresolved = [];
    private readonly HashSet<(Guid, string)> _uncertain = [];
    private readonly HashSet<KevPrior> _verified = [], _inconclusive = [];
    private readonly List<KevMatch> _matches = [];
    private readonly int _unidentified;
    private int _apps, _appsReady, _os, _osReady, _packages, _packagesReady, _excluded;
    private int _appsWithoutRule, _historyBuilds, _observedPackages;
    private int _screenedApps, _unidentifiedApps, _withoutMapping;
    private DateTimeOffset? _expires;
    internal readonly HashSet<Guid> PackagesCurrent = [];
    public static readonly TimeSpan InventoryMaxAge = TimeSpan.FromHours(24);

    public KevInventoryBuilder(DateTimeOffset now, DateTimeOffset cutoff, DateTimeOffset catalogueUtc,
        string? catalogueVersion, IReadOnlySet<string> catalogue, IReadOnlySet<string> microsoft,
        IReadOnlyList<KevHost> hosts, IReadOnlyList<KevPrior> prior, IReadOnlyList<CpeMapping> mappings,
        IReadOnlyList<CveNotAffected> overrides, IReadOnlyList<KevAssessment> assessments,
        IReadOnlyList<KevProof> proofs, KevEvidence evidence,
        IEnumerable<(string Id, string? Vendor, string? Product)> names)
    {
        _now = now;
        _cutoff = cutoff;
        _catalogueUtc = catalogueUtc;
        _catalogueVersion = catalogueVersion;
        _catalogue = catalogue;
        _microsoft = microsoft;
        _devices = hosts.Where(h => !string.IsNullOrWhiteSpace(h.Serial)).ToDictionary(h => h.Id, h => KevDeviceClock.Key(h.Serial));
        _unidentified = hosts.Count - _devices.Count;
        _prior = prior.ToLookup(p => p.HostId);
        _mappings = mappings.ToDictionary(m => (m.SubjectKind, m.SubjectKey));
        _overrides = overrides.ToDictionary(o => (o.CpeMappingId, o.CveId));
        _assessments = assessments.ToDictionary(a => (a.MappingId, a.Version));
        _proofs = proofs.ToLookup(p => (p.MappingId, p.Version));
        if (Usable(evidence.NvdUtc) && evidence.Nvd != null)
        {
            _nvd = evidence.Nvd;
            var directory = evidence.Winget;
            if (directory != null)
            {
                var expires = directory.PublishedUtc + WingetCatalogue.MaximumAge;
                if (directory.PublishedUtc > now || expires <= now + KevExposureRefresh.Interval) directory = null;
                else Limit(expires);
            }
            _applicationIndex = new(_nvd, catalogue, names, directory);
            _advisoryUtc = evidence.NvdUtc;
            Limit(evidence.NvdUtc!.Value + KevEvidence.MaximumAge);
        }
        if (hosts.Any(h => h.Platform == "windows") && Usable(evidence.WindowsUtc) && evidence.Windows != null)
        {
            _windows = evidence.Windows;
            Limit(evidence.WindowsUtc!.Value + KevEvidence.MaximumAge);
            if (evidence.WindowsUtc < _advisoryUtc) _advisoryUtc = evidence.WindowsUtc;
        }
        if (Usable(evidence.OfficeUtc) && evidence.Office != null)
        {
            _office = evidence.Office;
            Limit(evidence.OfficeUtc!.Value + KevEvidence.MaximumAge);
            if (evidence.OfficeUtc < _advisoryUtc) _advisoryUtc = evidence.OfficeUtc;
        }
        foreach (var id in catalogue)
            if (_nvd == null || !_nvd.Published.ContainsKey(id) || _nvd.Unresolved.Contains(id)) _unresolved.Add(id);
        foreach (var host in hosts)
        {
            var r = host.Receipt;
            _gaps.Add(host.Id, new());
            if (Current(host.Id, r?.ApplicationsUtc, r?.ApplicationsComplete, "missing_apps")) _appsCurrent.Add(host.Id);
            if (Current(host.Id, r?.OperatingSystemUtc, true, "missing_os")) _osCurrent.Add(host.Id);
            var packages = host.Platform == "windows" ? r?.WindowsPackages() : null;
            var currentWindowsScan = _appsCurrent.Contains(host.Id) && _osCurrent.Contains(host.Id);
            if (packages != null)
            {
                if (!packages.Complete)
                {
                    _missing.Add(host.Id);
                    _failed.Add(host.Id);
                    Gap(host.Id, "missing_store");
                }
                foreach (var row in packages.Families)
                    if (row.PerUser is { } user)
                        _families[(host.Id, CpeMapping.Normalize(row.Name), row.Version, user)] = row.Family;
                foreach (var title in packages.DisputedTitles ?? [])
                    _disputedFamilies.Add((host.Id, CpeMapping.Normalize(title)));
                if (currentWindowsScan && packages.SignedUserCopies is { Count: > 0 and <= 512 } copies)
                    _signedUserCopies.Add(host.Id, copies);
                foreach (var code in packages.InstallerCodes ?? [])
                    if (Guid.TryParseExact(code, "B", out var guid) && guid != Guid.Empty)
                        _registeredInstallers.Add((host.Id, guid));
            }
            // A client without the extra-version read can report a clean primary.
            // Closing a finding from that read needs an explicit, complete scan.
            if (!currentWindowsScan || packages is not { Complete: true, SignedUserCopies.Count: <= 512 })
                foreach (var priorCopy in _prior[host.Id].Where(p => p.Evidence?.SignedUserCopy == true && _catalogue.Contains(p.Cve)))
                {
                    _inconclusive.Add(priorCopy);
                    _pending.Add(host.Id);
                    Gap(host.Id, "missing_store", priorCopy.Product);
                }
            // A running browser version is gone only if the agent read every browser process.
            // An older agent or a failed read cannot close it; keep the original clock.
            if (host.Platform == "windows" && (r?.RunningBrowsersComplete != true || !_appsCurrent.Contains(host.Id)))
                foreach (var priorRunning in _prior[host.Id].Where(p => p.Evidence?.RunningBrowser == true && _catalogue.Contains(p.Cve)))
                {
                    _inconclusive.Add(priorRunning);
                    _pending.Add(host.Id);
                    Gap(host.Id, "running_browser", $"{priorRunning.Product} {priorRunning.Evidence!.Version}", priorRunning.Cve);
                }
            // A new OS build does not establish that a Framework fix was installed.
            foreach (var priorOffer in _prior[host.Id].Where(p => p.Source == "msrc-framework" && _catalogue.Contains(p.Cve)))
                _missingOffers.Add((host.Id, priorOffer.Cve));
            if (host.Platform == "windows" && r?.AllUserProfilesScanned != true)
            {
                _missing.Add(host.Id);
                Gap(host.Id, "missing_profiles");
                foreach (var old in _prior[host.Id].Where(p => p.Evidence?.PerUser == true))
                    _inconclusive.Add(old);
            }
            if (host.Platform == "linux")
            {
                if (host.Ecosystem == null) _unsupported.Add(host.Id);
                if (Current(host.Id, r?.PackagesUtc, r?.PackagesComplete, "missing_packages") && _osCurrent.Contains(host.Id) && host.Ecosystem != null)
                    PackagesCurrent.Add(host.Id);
            }
        }
    }

    // Do not let one nearly expired subject invalidate a whole generation in seconds.
    private bool Usable(DateTimeOffset? received) => KevEvidence.Fresh(received, _now) &&
        received + KevEvidence.MaximumAge > _now + KevExposureRefresh.Interval;

    private void Limit(DateTimeOffset expires)
    {
        if (_expires == null || expires < _expires) _expires = expires;
    }

    private bool Current(Guid id, DateTimeOffset? at, bool? complete, string missing)
    {
        if (complete != true || at == null)
        {
            _missing.Add(id);
            Gap(id, missing);
            if (complete == false) { _failed.Add(id); Gap(id, "failed_inventory"); }
            return false;
        }
        if (at > _now || at + InventoryMaxAge <= _now + KevExposureRefresh.Interval) { _stale.Add(id); Gap(id, "stale_inventory"); Gap(id, missing); return false; }
        Limit(at.Value + InventoryMaxAge);
        return true;
    }

    public void AdditionalApplications(KevHost host)
    {
        // The registry, installed AppX packages and a retained profile may all
        // describe the same user version. Keep its live evidence exactly once.
        var signed = _signedUserCopies.GetValueOrDefault(host.Id)?
            .ToDictionary(row => (CpeMapping.Normalize(row.Name), row.Version));
        foreach (var copy in host.Receipt?.AdditionalVersions() ?? [])
        {
            WindowsPackageFamily? family = null;
            if (copy.PerUser) signed?.Remove((CpeMapping.Normalize(copy.Name), copy.Version), out family);
            Application(host, copy.Name, copy.Version, copy.PerUser, additional: true, publisher: copy.Publisher,
                signedFamily: family?.Family, running: copy.Running);
        }
        if (signed != null)
            foreach (var row in signed.Values)
                Application(host, row.Name, row.Version, perUser: true, additional: true, signedFamily: row.Family);
    }

    public void Application(KevHost host, string name, string version, bool perUser = false, bool additional = false,
        DateTimeOffset? observed = null, string? winget = null, string? publisher = null, string? installer = null,
        bool managesPackages = false, string? signedFamily = null, bool running = false)
    {
        var subject = CpeMapping.Normalize(name);
        if (perUser) _liveUserCopies.Add((host.Id, subject, version));
        _apps++;
        Subject(host, CpeSubjectKind.Application, subject, name, version, perUser, additional, observed,
            winget: winget, publisher: publisher, installer: installer, managesPackages: managesPackages,
            signedFamily: signedFamily, running: running);
    }

    public void OperatingSystem(KevHost host, IEnumerable<HostUpdateHistoryEntry>? history = null)
    {
        _os++;
        var os = OperatingSystemSubject.Derive(host.Os, host.OsId, host.OsVersion);
        if (os?.Version == null) { _missing.Add(host.Id); Gap(host.Id, "missing_os"); return; }
        if (history != null && KevWindowsHistory.CorroboratedAt(host, history, _now) is { } observed)
        {
            // Keep the missing receipt and all of its closure safeguards. This evidence
            // is sufficient to check the build, never to approve a patch or a removal.
            _corroborated.Add(host.Id);
            Limit(observed + InventoryMaxAge);
            _gaps[host.Id].Reasons.Remove("missing_os");
            Gap(host.Id, "windows_history");
        }
        Subject(host, CpeSubjectKind.OperatingSystem, os.SubjectKey, os.DisplayName, os.Version);
    }

    private void Subject(KevHost host, CpeSubjectKind kind, string subject, string display, string version,
        bool perUser = false, bool additional = false, DateTimeOffset? observed = null, bool historical = false,
        string? winget = null, string? publisher = null, string? installer = null, bool managesPackages = false,
        string? signedFamily = null, bool running = false)
    {
        var os = kind == CpeSubjectKind.OperatingSystem;
        var mapping = _mappings.GetValueOrDefault((kind, subject));
        var id = host.Id;
        var current = !historical && (os ? _osCurrent : _appsCurrent).Contains(id);
        var install = !os && !historical && host.Platform == "windows"
            ? new KevApplicationIndex.Installation(!perUser && !additional ? winget : null, publisher,
                additional ? signedFamily : _families.GetValueOrDefault((id, subject, version, perUser)),
                additional ? null : installer)
            {
                DisputedFamily = !additional && _disputedFamilies.Contains((id, subject)),
                ManagesPackages = !perUser && !additional && managesPackages,
                RegisteredInstaller = !perUser && !additional && Guid.TryParseExact(installer, "B", out var code) &&
                    _registeredInstallers.Contains((id, code))
            }
            : default;
        var search = os ? null : _applicationIndex?.Search(subject, version, install);
        if (search != null) _screenedApps++;
        // Each previously affected product needs independent evidence. A clean app cannot
        // clear a package of the same name or a second copy whose version cannot be parsed.
        IEnumerable<KevPrior> Previous() => _prior[id].Where(p => Same(p.Product, display) &&
            !p.IsPackage && p.Source != "msrc-framework" && (p.Evidence == null || p.Evidence.OperatingSystem == os));
        // A negative for a signed user copy or a title mapping cannot resolve
        // a disputed primary. Keep the original clock until the dispute clears.
        if (install.DisputedFamily)
        {
            _pending.Add(id);
            _inconclusive.UnionWith(Previous());
        }
        void NeedsMapping()
        {
            Gap(id, "unmapped", display);
            if (search != null) _gaps[id].Candidates.UnionWith(search.Candidates);
            (mapping?.Status == CpeMappingStatus.Suggested ? _suggested : _unmapped).Add($"{kind}/{subject}");
            _pending.Add(id);
            // A negative for a different copy can otherwise override the pending host
            // and remove the original detection clock, in either inventory order.
            if (_prior.Contains(id)) _inconclusive.UnionWith(Previous());
        }
        if (mapping?.Status == CpeMappingStatus.NotApplicable)
        {
            if (!os) _excluded++;
            else _unsupported.Add(id);
            if (current)
                foreach (var prior in Previous()) _verified.Add(prior);
            return;
        }
        if (mapping?.ReconfirmationPending == true)
        {
            if (!os) _unidentifiedApps++;
            NeedsMapping();
            return;
        }
        if (os && host.Platform == "windows")
        {
            Windows(host, subject, display, version, mapping, current);
            return;
        }

        // Before receipts, only an untouched machine installation dates its own
        // version. A registration and matching history also establish the platform.
        var original = !current && !historical && !os && host.Receipt == null && !perUser && !additional &&
            observed is { } atRow && UsableObservation(atRow);
        var paired = original && _corroborated.Contains(id) && host.RegistrationUtc is { } registration &&
            (observed!.Value - registration).Duration() <= Host.OnlineWindow;
        var stored = !current && !historical && !original;
        var platform = _osCurrent.Contains(id) || paired || stored ? host.Platform : null;
        var identity = KevProductIdentity.Resolve(kind, subject, mapping, version);
        // A current machine registration can identify a new subscription locale before
        // discovery. Require the publisher, Click-to-Run SKU, locale and an exact release.
        var microsoftPublisher = string.Equals(publisher, "Microsoft Corporation", StringComparison.OrdinalIgnoreCase);
        var subscription = !os && !perUser && !additional && platform == "windows" && _nvd != null &&
            (current || (paired && observed >= host.BootUtc)) ? _office?.FixedIn(subject, version) : null;
        var registeredOffice = subscription is { Count: > 0 } && !install.DisputedFamily &&
            install.Family == null && install.Winget == null && OfficeKevEvidence.MatchesRegistration(subject, installer);
        var automaticOffice = identity == null && current && registeredOffice && microsoftPublisher &&
            search?.Product == null && mapping?.Status != CpeMappingStatus.Confirmed;
        if (automaticOffice)
        {
            identity = new("a", "microsoft", "365_apps");
            mapping = null;
            // An inferred subscription must never close a previous finding for this title.
            foreach (var prior in Previous())
            {
                _inconclusive.Add(prior);
                _pending.Add(id);
            }
        }
        if (!os && !historical && identity == null && platform == "windows" &&
            KevProductIdentity.WindowsComponent(subject, version) is { } component)
        {
            if (mapping?.Status == CpeMappingStatus.Confirmed)
            {
                // A stale confirmation still needs review. A negative for the corrected
                // component cannot close a held detection under a different product.
                NeedsMapping();
            }
            mapping = null;
            identity = component;
        }
        // NVD lists Chromium CVEs against Google Chrome only. Microsoft's monthly documents give
        // the fixed Edge version for each one it ships, so the installed Edge is compared with that.
        // A suggested mapping is set aside as for Office. No patch authority comes from this.
        var edge = !os && !historical && host.Platform == "windows" && _windows is { EdgeCves.Count: > 0 } &&
            subject == "microsoft edge" && (publisher == null || microsoftPublisher) &&
            (identity == null ? mapping?.Status != CpeMappingStatus.Confirmed
                : identity.Value is { Vendor: "microsoft", Product: "edge_chromium" });
        if (edge && identity == null)
        {
            identity = new("a", "microsoft", "edge_chromium");
            mapping = null;
        }
        // A vendor bulletin that NVD's configuration contradicts (KevVendorBulletins). The same
        // limits as Edge: a fresh Windows title, no confirmed mapping and no patch authority.
        var bulletin = !os && !historical && host.Platform == "windows" && identity == null &&
            mapping?.Status != CpeMappingStatus.Confirmed && KevVendorBulletins.IsCitrixReceiver(subject, publisher);
        if (bulletin)
        {
            identity = new("a", "citrix", "receiver");
            mapping = null;
        }
        // Search every received title on every generation. The product is inferred
        // afresh, without waiting for the slower suggestion or full CVE queues.
        // This branch cannot change mapping status or supply patch authority.
        var inferred = identity == null && mapping?.Status != CpeMappingStatus.Confirmed &&
            search?.Product != null;
        if (inferred)
        {
            identity = search!.Product;
            mapping = null;
        }
        if (identity == null)
        {
            if (search is { Identified: true } && mapping?.Status != CpeMappingStatus.Confirmed)
            {
                // Check independent package identities against the current product index.
                // They can never clear an exposure, approve a patch or establish a clean
                // host. A related product, an installer alone or an unknown version is
                // still waiting for a comparable rule, even with the exact package known.
                _pending.Add(id);
                _inconclusive.UnionWith(Previous());
                _gaps[id].Candidates.UnionWith(search.Candidates);
                Gap(id, "package_rule", display);
                if (!search.Independent || search.Candidates.Count != 0 || !version.Contains('.') ||
                    !version.Split('.').All(p => uint.TryParse(p, System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out _))) return;
                if (current || paired)
                {
                    if (paired) Limit(observed!.Value + InventoryMaxAge);
                    _appsReady++;
                    _withoutMapping++;
                    _appsWithoutRule++;
                    _assessed.Add(id);
                }
                else if (stored && observed <= _now && (host.Receipt == null || host.Receipt.ApplicationsUtc <= _now))
                    _gaps[id].StoredApplications++;
                return;
            }
            if (!os) _unidentifiedApps++;
            NeedsMapping();
            return;
        }
        // A changed platform invalidates the old list. For a retained installation
        // require its own original observation, never a last-seen or edit timestamp.
        if (stored)
        {
            var retained = os ? host.Receipt?.OperatingSystemUtc :
                additional ? host.Receipt?.ApplicationsUtc : observed;
            if (retained == null || retained > _now ||
                (host.Receipt != null && !os && (host.Receipt.ApplicationsUtc == null || host.Receipt.ApplicationsUtc > _now)))
                return;
        }
        var release = CpeComponentIdentity.ReleaseVersion(subject, identity.Value.Vendor, identity.Value.Product, version);
        if (string.IsNullOrWhiteSpace(release) || !release.Split('.').All(p =>
                uint.TryParse(p, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _)))
        {
            _pending.Add(id);
            Gap(id, "unverified_version", display);
            _inconclusive.UnionWith(Previous());
            return;
        }

        var key = (identity.Value, release, platform);
        if (!_versions.TryGetValue(key, out var decisions))
            _versions.Add(key, decisions = _nvd?.Evaluate(key.Item1, release, platform) ??
                System.Collections.Frozen.FrozenDictionary<string, bool?>.Empty);
        // WebView2 shares the product identity. Keep Edge's own evidence out of the shared cache.
        if (edge) decisions = WithEdge(decisions, release);
        var vendor = bulletin ? KevVendorBulletins.Evaluate(subject, version, publisher) : null;
        if (vendor is { Count: > 0 })
        {
            // The bulletin replaces a rule that lists only the fixed build as vulnerable, including
            // its "undecided": NVD's false for a later Receiver line must never close a finding.
            var merged = new Dictionary<string, bool?>(decisions);
            foreach (var (cve, decision) in vendor) merged[cve] = decision;
            decisions = merged;
        }

        if (stored)
        {
            // Run today's rules for offline inventory too. Never enter the current
            // match, closure, clock or enforcement paths with these results.
            if (_nvd == null || (decisions.Count != 0 && !decisions.Any(d => d.Value != null && _catalogue.Contains(d.Key)))) return;
            if (os) _gaps[id].StoredSystems++;
            else _gaps[id].StoredApplications++;
            foreach (var (cve, affected) in decisions)
                if (affected == true && (mapping == null || !Excluded(mapping, version, cve)))
                    StoredCandidate(id, display, version, cve);
            return;
        }

        // Microsoft can prove an included fix, never that an optional component is present.
        // Before receipts, also require the original, same-boot Click-to-Run registration.
        var mappedOffice = mapping is { IsAssessable: true, Vendor: "microsoft", Product: "365_apps" } &&
            (current || (registeredOffice && (microsoftPublisher || publisher == null)));
        var office = automaticOffice || mappedOffice ? subscription : null;
        bool Fixed(string cve) => office?.Contains(cve) == true && _microsoft.Contains(cve);
        var assessment = mapping == null ? null : _assessments.GetValueOrDefault((mapping.Id, version));
        var local = assessment is { Failed: false, Assessed: { } at } &&
            at == assessment.Checked && at > _cutoff + KevExposureRefresh.Interval && at <= _now;
        bool ConflictingProof(string cve) => local && _proofs[(mapping!.Id, version)]
            .Any(p => p.Cve == cve && p.ProvenAt == assessment!.Assessed);

        if (!current)
        {
            // A contemporaneous Windows report can screen a known product against the
            // full index. Without it we require an explicit product/version decision.
            // Neither path supplies evidence of a removal or a patch mapping.
            var checkedVersion = paired && _nvd != null && decisions.Count == 0;
            if (checkedVersion) _appsWithoutRule++;
            foreach (var (cve, affected) in decisions)
            {
                if (!_catalogue.Contains(cve) || (mapping != null && Excluded(mapping, version, cve))) continue;
                if (Fixed(cve))
                {
                    if (affected == true || ConflictingProof(cve))
                    {
                        _uncertain.Add((id, cve));
                        _pending.Add(id);
                    }
                    else checkedVersion = true;
                    continue;
                }
                if (affected == null)
                {
                    _uncertain.Add((id, cve));
                    _pending.Add(id);
                    continue;
                }
                checkedVersion = true;
                if (affected == true)
                    _matches.Add(new(id, cve, display, version, historical ? "nvd-kev-profile" : "nvd-kev-observed",
                        SubjectKey: subject, PerUser: historical));
            }
            if (checkedVersion)
            {
                Limit(observed!.Value + InventoryMaxAge);
                _assessed.Add(id);
                _appsReady++;
                if (mapping?.IsAssessable != true) _withoutMapping++;
            }
            return;
        }

        // A confirmed CPE query can supply a positive before the bulk catalogue catches up.
        // Its absence cannot certify closure, and a specific index decision always wins.
        var hasRule = decisions.Keys.Any(_catalogue.Contains);
        var checkedAny = _nvd != null && (!hasRule || decisions.Any(d => _catalogue.Contains(d.Key) &&
            (Fixed(d.Key) ? d.Value != true && !ConflictingProof(d.Key) : d.Value != null)));
        // The assessment and its proof are keyed by the original inventory version,
        // even when the NVD request used the release without a desktop build suffix.
        // Only an unmodified version on the primary installation can authorise a patch.
        var confirmedMapping = identity.Value.SoftwareEdition == null && mapping is { IsAssessable: true };
        var patchMappingId = confirmedMapping && release == version && !additional && !perUser ? mapping?.Id : null;
        if (local && mapping != null && confirmedMapping)
        {
            foreach (var proof in _proofs[(mapping.Id, version)])
            {
                if (Excluded(mapping, version, proof.Cve)) continue;
                if (Fixed(proof.Cve))
                {
                    if (proof.ProvenAt != null && proof.ProvenAt == assessment!.Assessed)
                    {
                        _uncertain.Add((id, proof.Cve));
                        _pending.Add(id);
                    }
                    continue;
                }
                if (decisions.ContainsKey(proof.Cve)) continue;
                if (proof.ProvenAt == null || proof.ProvenAt != assessment!.Assessed)
                {
                    _uncertain.Add((id, proof.Cve));
                    _pending.Add(id);
                    continue;
                }
                checkedAny = true;
                hasRule = true;
                Limit(proof.ProvenAt.Value + (_now - _cutoff));
                _matches.Add(new(id, proof.Cve, display, version, "nvd-cpe", SubjectKey: subject,
                    MappingId: patchMappingId, OperatingSystem: os, PerUser: perUser, SignedUserCopy: signedFamily != null, RunningBrowser: running));
            }
        }
        if (_nvd == null)
        {
            _pending.Add(id);
            if (assessment?.Failed == true) _failed.Add(id);
            else if (assessment?.Assessed != null && !local) _stale.Add(id);
        }
        if (checkedAny)
        {
            _assessed.Add(id);
            if (os) _osReady++;
            else
            {
                _appsReady++;
                if (mapping?.IsAssessable != true) _withoutMapping++;
                if (!hasRule) _appsWithoutRule++;
            }
        }
        foreach (var (cve, affected) in decisions)
        {
            if (!_catalogue.Contains(cve) || (mapping != null && Excluded(mapping, version, cve))) continue;
            if (Fixed(cve))
            {
                if (affected == true)
                {
                    _uncertain.Add((id, cve));
                    _pending.Add(id);
                }
                continue;
            }
            var fromEdge = edge && _windows!.EdgeCves.Contains(cve);
            if (affected == true) _matches.Add(new(id, cve, display, version,
                fromEdge ? "msrc-edge" : vendor?.ContainsKey(cve) == true ? "vendor-kev"
                    : inferred || automaticOffice ? "nvd-kev-auto" : "nvd-kev",
                FixedVersion: fromEdge ? _windows!.EdgeFixedVersion(cve) : null,
                SubjectKey: subject, MappingId: patchMappingId,
                OperatingSystem: os, PerUser: perUser, SignedUserCopy: signedFamily != null, RunningBrowser: running));
            if (affected == null)
            {
                _uncertain.Add((id, cve));
                _pending.Add(id);
            }
        }
        foreach (var prior in Previous())
        {
            if (Fixed(prior.Cve) && _uncertain.Contains((id, prior.Cve)))
                _inconclusive.Add(prior);
            else if (Fixed(prior.Cve) || (mapping != null && Excluded(mapping, version, prior.Cve)) ||
                (decisions.TryGetValue(prior.Cve, out var affected) && affected == false))
                _verified.Add(prior);
            else if (!decisions.TryGetValue(prior.Cve, out var decision) || decision == null)
            {
                // NVD may move one CVE off this product while leaving another
                // rule intact. Only an explicit negative can retire that pair.
                _inconclusive.Add(prior);
                if (_catalogue.Contains(prior.Cve))
                {
                    _pending.Add(id);
                    Gap(id, "pending_advisories", candidate: prior.Cve);
                }
            }
        }
    }

    private readonly Dictionary<string, IReadOnlyDictionary<string, bool?>> _edgeVersions = new(StringComparer.Ordinal);

    // An explicit NVD decision wins. Microsoft's Edge evidence fills only what NVD leaves open.
    private IReadOnlyDictionary<string, bool?> WithEdge(IReadOnlyDictionary<string, bool?> nvd, string version)
    {
        if (!_edgeVersions.TryGetValue(version, out var edge))
            _edgeVersions.Add(version, edge = _windows!.EvaluateEdge(version));
        var merged = new Dictionary<string, bool?>(nvd);
        foreach (var (cve, decision) in edge)
            if (!merged.TryGetValue(cve, out var existing) || existing == null) merged[cve] = decision;
        return merged;
    }

    private bool Excluded(CpeMapping mapping, string version, string cve) =>
        _overrides.TryGetValue((mapping.Id, cve), out var decision) && decision.AppliesTo(mapping, version);

    private void Windows(KevHost host, string subject, string display, string version, CpeMapping? mapping, bool current)
    {
        var id = host.Id;
        if (_windows == null || _microsoft.Count == 0)
        {
            _unresolved.UnionWith(_microsoft);
            _pending.Add(id);
            Gap(id, "pending_advisories");
            return;
        }
        var iis = current && host.Receipt?.HasCurrentRegistration() == true ? host.Receipt.IisWebServerInstalled : null;
        if (!_builds.TryGetValue((subject, version, iis), out var decisions))
            _builds.Add((subject, version, iis), decisions = _windows.Evaluate(subject, version, iis));
        if (!current && !_corroborated.Contains(id))
        {
            // A build from before the last verified inventory can prioritise a rescan only.
            if (host.Receipt?.OperatingSystemUtc > _now) return;
            foreach (var d in decisions)
            {
                if (!_microsoft.Contains(d.Cve) || (mapping != null && Excluded(mapping, version, d.Cve))) continue;
                if (d.Affected == true || (d.Affected == false && d.FixedVersion != null))
                    _gaps[id].StoredSystems = 1;
                if (d.Affected == true) StoredCandidate(id, display, version, d.Cve);
            }
            return;
        }
        var covered = false;
        var previous = _prior[id].Where(p => p.Source == "msrc" || p.Evidence?.OperatingSystem == true ||
            (p.Evidence == null && !p.IsPackage && p.Source != "msrc-framework" && Same(p.Product, display))).ToLookup(p => p.Cve);
        var requested = new HashSet<string>();
        foreach (var d in decisions)
        {
            if (!_microsoft.Contains(d.Cve)) continue;
            requested.Add(d.Cve);
            if (mapping != null && Excluded(mapping, version, d.Cve))
            {
                if (current) _verified.UnionWith(previous[d.Cve]);
                continue;
            }
            if (d.Affected == null)
            {
                if (d.Gap != WindowsKevGap.FrameworkOffer) _pending.Add(id);
                switch (d.Gap)
                {
                    case WindowsKevGap.Component:
                        Gap(id, "windows_component", candidate: d.Cve);
                        _uncertain.Add((id, d.Cve));
                        break;
                    case WindowsKevGap.ComponentAbsent:
                        // Shown on its own so a build-only scanner's finding is explained, not silent.
                        // Still uncertain: an earlier finding keeps its clock until a fixed build.
                        Gap(id, "component_absent", $"{d.Cve}: IIS not installed", d.Cve);
                        _uncertain.Add((id, d.Cve));
                        break;
                    case WindowsKevGap.FrameworkOffer:
                        _missingOffers.Add((id, d.Cve));
                        break;
                    case WindowsKevGap.Build:
                        Gap(id, "unverified_version", $"{display} {version}");
                        break;
                    case WindowsKevGap.Release:
                        Gap(id, "windows_release");
                        break;
                    case WindowsKevGap.Channel:
                        Gap(id, "servicing_channel");
                        break;
                    default:
                        _unresolved.Add(d.Cve);
                        Gap(id, "pending_advisories");
                        break;
                }
                continue;
            }
            covered |= d.Affected == true || d.FixedVersion != null;
            if (d.Affected == true)
                _matches.Add(new(id, d.Cve, display, version, current ? "msrc" : "msrc-history", d.FixedVersion, d.Kb, subject,
                    current && !d.ComponentEvidence && mapping is { IsAssessable: true } ? mapping.Id : null, true));
            else if (current) _verified.UnionWith(previous[d.Cve]);
        }
        if (requested.Count != _microsoft.Count)
        {
            _pending.Add(id);
            _unresolved.UnionWith(_microsoft.Except(requested));
        }
        if (covered)
        {
            _osReady++;
            if (!current) _historyBuilds++;
            _assessed.Add(id);
        }
        else _pending.Add(id);
    }

    private static bool Same(string? prior, string current) =>
        string.Equals(prior?.Trim(), current.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool SameInstallation(KevProductEvidence prior, KevMatch current)
    {
        if (!Same(prior.Product, current.Product) || prior.PerUser != current.PerUser ||
            prior.OperatingSystem != current.OperatingSystem ||
            KevProductEvidence.IsPackageSource(prior.Source) != KevProductEvidence.IsPackageSource(current.EvidenceSource))
            return false;
        if (prior.SignedUserCopy && (!current.SignedUserCopy || prior.Version != current.Version)) return false;
        if (prior.RunningBrowser && (!current.RunningBrowser || prior.Version != current.Version)) return false;
        if (prior.Source != "msrc-framework") return current.EvidenceSource != "msrc-framework";
        return current.EvidenceSource == prior.Source && current.Kb == prior.Kb &&
            (prior.FrameworkOffer is not { } old || (current.FrameworkOffer is { } offer &&
                old.UpdateId == offer.UpdateId && old.SubjectKey == offer.SubjectKey));
    }

    public void PackageTotals(Guid id, int count, int ready, int failures, int stale, DateTimeOffset? oldest, int unsupported = 0)
    {
        _packages += count;
        if (unsupported > 0) _unsupported.Add(id);
        if (_storedPackages.Contains(id) && oldest != null) Limit(oldest.Value + (_now - _cutoff));
        if (_observedDpkg.TryGetValue(id, out var at))
        {
            _observedPackages += ready;
            Limit(at + InventoryMaxAge);
        }
        else if (PackagesCurrent.Contains(id)) _packagesReady += ready;
        else return;
        if (ready > 0)
        {
            _assessed.Add(id);
            if (oldest != null) Limit(oldest.Value + (_now - _cutoff));
        }
        if (ready < count) { _pending.Add(id); Gap(id, "pending_packages"); }
        if (failures > 0) _failed.Add(id);
        if (stale > 0) _stale.Add(id);
    }

    public void PackageMatch(Guid id, string name, string version, string cve)
    {
        if (PackagesCurrent.Contains(id)) _matches.Add(new(id, cve, name, version, "osv"));
    }

    public void PartialPackageMatch(Guid id, string name, string version, string cve, DateTimeOffset at)
    {
        if (!PackagesCurrent.Contains(id)) return;
        _assessed.Add(id);
        Limit(at + (_now - _cutoff));
        PackageMatch(id, name, version, cve);
    }

    public void PackageChecked(Guid id, string name)
    {
        if (!PackagesCurrent.Contains(id)) return;
        foreach (var prior in _prior[id].Where(p => Same(p.Product, name) && (p.Source == null || p.IsPackage)))
            _verified.Add(prior);
    }

    public KevInventory Build()
    {
        int Count(IEnumerable<Guid> ids) => ids.Where(_devices.ContainsKey).Select(id => _devices[id]).Distinct().Count();
        _pending.UnionWith(_missingOffers.Select(p => p.HostId));
        var blocked = _pending.Concat(_stale).Concat(_missing).Concat(_failed).Concat(_unsupported).ToHashSet();
        if (_unresolved.Count > 0) blocked.UnionWith(_devices.Keys);
        _verified.ExceptWith(_inconclusive);
        var previous = _prior.SelectMany(group => group).ToLookup(p => (p.HostId, p.Cve));
        var verified = previous.Where(g => !_uncertain.Contains(g.Key) && g.All(_verified.Contains))
            .Select(g => g.Key).ToHashSet();
        var current = _matches.ToLookup(m => (m.HostId, m.Cve));
        // A different installation can keep the pair active on a fully assessed
        // host. Never discard another Framework offer or its reversible evidence.
        var held = previous.Where(g => current.Contains(g.Key))
            .SelectMany(g => g.Where(p => p.Evidence != null && (p.Source == "msrc-framework" ||
                (blocked.Contains(g.Key.HostId) && (!_verified.Contains(p) || _uncertain.Contains(g.Key)))) &&
                !current[g.Key].Any(m => SameInstallation(p.Evidence, m))))
            .ToLookup(p => (p.HostId, p.Cve), p => p.Evidence! with { Held = true });
        var coverage = new KevCoverage
        {
            CatalogueUtc = _catalogueUtc, CatalogueVersion = _catalogueVersion, AdvisoryUtc = _advisoryUtc,
            ManagedDevices = _devices.Values.Distinct().Count(), AssessedDevices = Count(_assessed),
            MissingInventoryDevices = Count(_missing), FailedDevices = Count(_failed), StaleDevices = Count(_stale),
            PendingDevices = Count(_pending), UnsupportedDevices = Count(_unsupported), UnidentifiedHosts = _unidentified,
            Applications = _apps, AssessedApplications = _appsReady, OperatingSystems = _os, AssessedOperatingSystems = _osReady,
            ScreenedApplications = _screenedApps, UnidentifiedApplications = _unidentifiedApps,
            AssessedApplicationsWithoutMapping = _withoutMapping,
            ApplicationsWithoutRule = _appsWithoutRule, HistoryCheckedWindowsBuilds = _historyBuilds,
            ObservedPackages = _observedPackages,
            LastKnownOnlyDevices = _gaps.Where(g => g.Value.HasStoredChecks && _devices.ContainsKey(g.Key))
                .Select(g => _devices[g.Key]).Except(_assessed.Where(_devices.ContainsKey).Select(id => _devices[id])).Count(),
            LastKnownApplications = _gaps.Values.Sum(r => r.StoredApplications),
            LastKnownOperatingSystems = _gaps.Values.Sum(r => r.StoredSystems),
            LastKnownPackages = _gaps.Values.Sum(r => r.StoredPackages),
            Packages = _packages, AssessedPackages = _packagesReady, UnmappedTitles = _unmapped.Count,
            SuggestedTitles = _suggested.Count, ExcludedInstallations = _excluded,
            UncertainFindings = _uncertain.Count, UnresolvedAdvisories = _unresolved.Count
        };
        return new(_catalogueUtc, _matches, blocked, coverage, _devices, _catalogue, verified, _expires, held, BuildGaps(),
            _frameworkConfirmations);
    }
}
