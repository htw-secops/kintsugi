using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kintsugi.Application.Vulnerabilities;
using Microsoft.Extensions.Caching.Memory;

namespace Kintsugi.Infrastructure.Vulnerabilities;

/// <summary>
/// Reads Microsoft's public monthly CVRF documents. Only the month leaves the server. The cache
/// holds compact product facts for the whole document so a later KEV listing can reuse it.
/// </summary>
public sealed class WindowsKevClient(
    HttpClient httpClient, IMemoryCache? cache = null, TimeProvider? timeProvider = null,
    WindowsKevDocumentCache? documents = null) : IWindowsKevClient, IDisposable
{
    private const string BaseUrl = "https://api.msrc.microsoft.com/cvrf/v3.0/cvrf/";
    private const int MaxDownloads = 16;
    // Start three hours before historical expiry. Even 132 months fit in
    // nine five-minute passes, with room for the hourly check and retries.
    private static readonly TimeSpan RenewalAge = TimeSpan.FromHours(21);
    private const int MaxDocumentBytes = 32 * 1024 * 1024;
    internal const int HistoryMonths = 132;
    private static readonly DateOnly FirstRelease = new(2016, 11, 1);
    private static readonly JsonSerializerOptions Wire = new() { AllowDuplicateProperties = false };
    private static readonly SemaphoreSlim DownloadGate = new(1, 1);
    private readonly IMemoryCache _cache = cache ?? new MemoryCache(new MemoryCacheOptions { SizeLimit = HistoryMonths });

    private static readonly Regex Cve = new(@"\ACVE-[0-9]{4}-[0-9]{4,12}\z", RegexOptions.CultureInvariant);
    private const RegexOptions IgnoreCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex Desktop = new(
        @"\AWindows (10|11)(?: Version ([0-9]{2}H[12]|[0-9]{4}))? for (x64-based|ARM64-based|32-bit) Systems\z", IgnoreCase);
    private static readonly Regex Server = new(
        @"\AWindows Server (20[0-9]{2})(?:, ([0-9]{2}H[12]) Edition)?( \(Server Core installation\))?\z", IgnoreCase);
    private static readonly Regex FrameworkProduct = new(
        @"\AMicrosoft \.NET Framework (?:3\.5|(?:3\.5 AND )?4\.[0-9](?:\.[0-9])?(?:/4\.[0-9](?:\.[0-9])?)*)"
        + @" on Windows (?:(10|11) version ([0-9]{2}H[12]|[0-9]{4})|Server (20[0-9]{2}))\z", IgnoreCase);
    // Microsoft lists each Chromium CVE it ships in Edge under these products, with the Edge version.
    private static readonly Regex EdgeProduct = new(
        @"\AMicrosoft Edge \(Chromium-based\)( Extended Stable)?\z", IgnoreCase);
    private static readonly Regex KnowledgeBase = new(@"\A(?:KB)?([0-9]{6,8})\z", IgnoreCase);

    // A Windows product ID also appears on advisories for optional roles, e.g. IIS and Hyper-V.
    // Require evidence of an inbox OS component before asserting a positive from an OS build.
    private const string VulnerabilitySuffix =
        @"(?: (?:Elevation of Privilege|Remote Code Execution|Security Feature Bypass|Information Disclosure|"
        + @"Denial of Service|Spoofing) Vulnerability)?\z";
    private static readonly Regex OperatingSystemComponent = new(
        @"\A(?:Microsoft )?Windows(?: (?:Kernel|Kernel-Mode Drivers?|Win32k|Win32 Kernel Subsystem|"
        + @"Common Log File System(?: Driver)?|NTFS|Desktop Window Manager(?: Core Library)?|Shell|HTTP\.sys|"
        + @"Ancillary Function Driver for WinSock|Update Stack|Base Driver|Graphics Component))?"
        + VulnerabilitySuffix, IgnoreCase);
    // MSRC's component tag (CVRF note type 7) names the component; the title is prose and often
    // names a binary instead ("Win32k" under "Windows Kernel", "NTLM Hash Disclosure" under
    // "Windows NTLM"). These tags name code that ships in every Windows installation Microsoft
    // lists as affected. A service that is present but stopped (Remote Desktop, RasMan, IKEEXT)
    // is still the code the cumulative update replaces. Optional roles and features (IIS,
    // Hyper-V, Active Directory, WSUS, SMBv1 server) are absent until installed, so they stay
    // off this list and keep requiring component evidence. The generic "Microsoft Windows" tag
    // also covers roles such as DNS Server, so it is not enough on its own.
    private static readonly FrozenSet<string> InboxComponentTags = new[]
    {
        "Windows Kernel", "Windows NT OS Kernel", "Windows Kernel-Mode Drivers", "Windows Win32K",
        "Windows Win32K - GRFX", "Windows Win32K - ICOMP", "Microsoft Graphics Component",
        "Windows Common Log File System Driver", "Windows Ancillary Function Driver for WinSock",
        "Windows Cloud Files Mini Filter Driver", "Windows Fast FAT Driver", "Windows NTFS", "Windows Storage",
        "Microsoft Streaming Service", "Desktop Window Manager", "Windows DWM", "Windows DWM Core Library",
        "Windows Shell", "Windows SmartScreen", "Windows Mark of the Web (MOTW)", "Internet Shortcut Files",
        "Windows MSHTML Platform", "MSHTML Framework", "Microsoft Scripting Engine", "Windows Scripting",
        "Microsoft Management Console", "Host Process for Windows Tasks", "Windows Task Scheduler",
        "Windows Error Reporting", "Windows Installer", "Windows User Profile Service",
        "Windows Power Dependency Coordinator", "Windows Event Tracing", "Windows Update Stack",
        "Windows Update", "Microsoft Windows Search Component", "Windows NTLM", "Windows ALPC", "Windows COM",
        "Windows COM+ Event System Service", "Windows Client/Server Runtime Subsystem",
        "Windows Cryptographic Services", "Windows CNG Key Isolation Service",
        "Windows Remote Procedure Call Runtime", "Microsoft Local Security Authority Server (lsasrv)",
        "WinVerifyTrust Signature Verification", "Windows HTTP.sys", "Windows SMB", "Windows SMB Client",
        "Windows Remote Access Connection Manager", "Windows IKE Extension", "Windows Remote Desktop",
        "Windows RDP", "Windows Print Spooler Components"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    // A tag can be broader than the advisory. A title naming an optional role vetoes the tag.
    private static readonly Regex OptionalComponentTitle = new(
        @"Internet Information Services|\bIIS\b|Hyper-V|Active Directory|\bDNS Server\b|\bDHCP Server\b|"
        + @"Server Update Service|\bWSUS\b|Routing and Remote Access|\bRRAS\b|Message Queuing|\bMSMQ\b|"
        + @"Remote Desktop (?:Gateway|Licensing|Connection Broker|Web Access)|\bRD Gateway\b|Failover Cluster|"
        + @"Network File System|\bNFS\b|Telnet|Certificate Services|Federation Services|Network Policy Server|"
        + @"Deployment Services|Admin Center|Subsystem for Linux|Windows Sandbox|Application Guard|Office|WordPad|"
        + @"SharePoint|Exchange Server|SQL Server|\.NET", IgnoreCase);
    private static readonly Regex IisComponent = new(
        @"\A(?:(?:Microsoft|Windows) )?(?:Internet Information Services(?: \(IIS\))?|IIS)" + VulnerabilitySuffix, IgnoreCase);
    private static readonly Regex FrameworkComponent = new(
        @"\A(?:Microsoft )?\.NET Framework" + VulnerabilitySuffix, IgnoreCase);

    public async Task<WindowsKevEvidence> ReadAsync(
        IReadOnlyDictionary<string, DateTimeOffset> publishedByCve, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var clock = timeProvider ?? TimeProvider.System;
        var now = clock.GetUtcNow();
        var current = new DateOnly(now.Year, now.Month, 1);
        var oldest = current <= FirstRelease.AddMonths(HistoryMonths - 1)
            ? FirstRelease : current.AddMonths(1 - HistoryMonths);
        var requested = new HashSet<string>(StringComparer.Ordinal);
        var publications = new Dictionary<string, DateOnly>(StringComparer.Ordinal);
        foreach (var (id, published) in publishedByCve)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cve = id.Trim().ToUpperInvariant();
            requested.Add(cve);
            var month = new DateOnly(published.UtcDateTime.Year, published.UtcDateTime.Month, 1);
            if (Cve.IsMatch(cve) && published <= now && month >= oldest)
                publications.TryAdd(cve, month);
        }

        var found = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<DateOnly>();
        var available = new Dictionary<DateOnly, WindowsKevDocument>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2), clock);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var downloads = 0;
        var restored = new HashSet<DateOnly>();
        var deferred = false;

        WindowsKevDocument? InMemory(CacheKey key)
        {
            var cached = _cache.Get<CachedMonth>(key)?.Document;
            return cached != null && cached.Remaining(key.Month, clock.GetUtcNow()) > TimeSpan.Zero ? cached : null;
        }

        DateTimeOffset? LastFailure(DateOnly month) => _cache.Get<CachedMonth>(new CacheKey(month))?.FailedUtc;

        void Remember(CacheKey key, WindowsKevDocument? document, DateTimeOffset? failedUtc = null)
        {
            // A failed attempt changes priority only. Never move the receipt
            // time, persist a failure or prevent an immediate retry.
            var remaining = document?.Remaining(key.Month, clock.GetUtcNow()) ?? TimeSpan.FromHours(1);
            if (remaining <= TimeSpan.Zero) return;
            _cache.Set(key, new CachedMonth(document, failedUtc),
                new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = remaining });
        }

        // This runs under the download gate. Recheck memory in case another
        // typed client filled it while this request waited.
        async Task<WindowsKevDocument?> LoadAsync(CacheKey key, WindowsKevDocument? renewing)
        {
            if (InMemory(key) is { } cached && !ReferenceEquals(cached, renewing)) return cached;
            var month = key.Month;
            var document = documents == null || renewing != null ? null : await documents.ReadAsync(month, budget.Token);
            if (document != null && document.Remaining(month, clock.GetUtcNow()) > TimeSpan.Zero)
            {
                restored.Add(month);
                Remember(key, document);
                return document;
            }
            else
            {
                // A hit consumes no network slot. Check older months even after
                // the last permitted download of this pass.
                if (downloads >= MaxDownloads) { deferred = true; return null; }
                var staged = false;
                if (renewing != null && documents != null && !documents.TryBeginRenewal(month, out staged))
                    return null;
                downloads++;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(20));
                Download? valid = null;
                try
                {
                    var result = await DownloadAsync(month, deadline.Token);
                    if (result is not { Facts.Count: > 0 } || (renewing != null && !result.Identified)) return null;
                    valid = result;
                }
                finally
                {
                    if (valid == null)
                    {
                        if (staged) documents!.RestoreAfterFailedDownload(month);
                        if (!cancellationToken.IsCancellationRequested) Remember(key, renewing, clock.GetUtcNow());
                    }
                }
                document = new(clock.GetUtcNow(), valid.Facts);
                // A later cancellation of optional persistence must not bring
                // back the superseded revision in this process either.
                Remember(key, document);
                if (documents != null && valid.Identified)
                {
                    try { await documents.WriteAsync(month, document, budget.Token); }
                    catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                    {
                        // Only the optional restart copy was interrupted. Keep
                        // the parsed facts and their original download time.
                    }
                }
            }
            return document;
        }

        async Task<WindowsKevDocument?> ReadMonthAsync(DateOnly month, WindowsKevDocument? renewing = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = new CacheKey(month);
            if (renewing == null && InMemory(key) is { } cached) return cached;
            if (budget.IsCancellationRequested) { deferred = true; return null; }
            try
            {
                await DownloadGate.WaitAsync(budget.Token);
                try { return await LoadAsync(key, renewing); }
                finally { DownloadGate.Release(); }
            }
            catch (Exception ex) when ((ex is HttpRequestException or IOException or JsonException or OperationCanceledException)
                && !cancellationToken.IsCancellationRequested)
            {
                if (budget.IsCancellationRequested || ex is OperationCanceledException) deferred = true;
                return null;
            }
        }

        async Task VisitAsync(DateOnly month)
        {
            if (month < oldest || month > current || !visited.Add(month)) return;
            var document = await ReadMonthAsync(month);
            if (document == null) return;
            available.Add(month, document);
            foreach (var id in document.Facts.Keys)
                if (publications.ContainsKey(id)) found.Add(id);
        }

        // Exact publication months first. Rotate failed months behind untried
        // ones so one unavailable batch cannot monopolise the entire budget.
        var releaseOrder = publications.Values.Distinct().OrderDescending().ToArray();
        foreach (var month in releaseOrder.OrderBy(LastFailure))
            await VisitAsync(month);

        // NVD publication and CISA listing can lag Microsoft's release. Try adjacent documents
        // only for a successful lookup that omitted a requested ID, never retry a failed month.
        foreach (var offset in new[] { -1, 1 })
            foreach (var (id, month) in publications.OrderByDescending(p => p.Value))
                if (!found.Contains(id) && available.ContainsKey(month) && (offset < 0 || month < current))
                    await VisitAsync(month.AddMonths(offset));

        // Mandatory lookups and renewals share a single time and request budget.
        // A restart can use the disk copy immediately and renew on the next pass.
        // The current month's one-hour lifetime is never eligible for early renewal.
        var due = available.Where(p => now - p.Value.ReceivedUtc >= RenewalAge)
            .OrderBy(p => LastFailure(p.Key)).ThenBy(p => p.Value.ReceivedUtc).ThenByDescending(p => p.Key).ToArray();
        foreach (var (month, original) in due)
        {
            if (restored.Contains(month)) { deferred = true; continue; }
            if (downloads >= MaxDownloads || budget.IsCancellationRequested)
            {
                deferred = true;
                break;
            }
            var replacement = await ReadMonthAsync(month, original);
            if (replacement == null) deferred = true;
            else available[month] = replacement;
        }

        // Rebuild from the selected documents. A revision can remove an advisory
        // and an old copy can expire during a failed request.
        var resolved = new Dictionary<string, WindowsKevAdvisory>(StringComparer.Ordinal);
        var completed = clock.GetUtcNow();
        // Network failures can change fetch order, never which revision wins.
        // Keep the publication months newest first, then the adjacent lookups.
        foreach (var month in releaseOrder.Union(available.Keys))
        {
            if (!available.TryGetValue(month, out var document)) continue;
            if (document.Remaining(month, completed) <= TimeSpan.Zero) { deferred = true; continue; }
            foreach (var (id, advisory) in document.Facts)
                if (publications.TryGetValue(id, out var published) && (published == month || !resolved.ContainsKey(id)))
                    resolved[id] = advisory;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (restored.Count > 0) documents?.ReportRestored(restored.Count);
        // A revision may have removed a previously available ID. Retry the
        // publication-lag search on the next pass, without the withdrawn row.
        if (found.Except(resolved.Keys).Any()) deferred = true;
        // A timeout waiting for the gate or the first document still needs
        // the next five-minute pass, even when there was no download progress.
        return new WindowsKevEvidence(requested, resolved.Values, moreDocumentsPending: deferred);
    }

    private sealed record Download(FrozenDictionary<string, WindowsKevAdvisory> Facts, bool Identified);
    private sealed record CachedMonth(WindowsKevDocument? Document, DateTimeOffset? FailedUtc);

    private async Task<Download?> DownloadAsync(DateOnly month, CancellationToken token)
    {
        var documentId = month.ToString("yyyy-MMM", CultureInfo.InvariantCulture);
        using var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl + documentId);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode != System.Net.HttpStatusCode.OK || response.Content.Headers.ContentLength > MaxDocumentBytes) return null;

        // Apply the same limit to chunked and decompressed bodies. The deadline covers the body too.
        await response.Content.LoadIntoBufferAsync(MaxDocumentBytes, token);
        using var stream = await response.Content.ReadAsStreamAsync(token);
        var document = await JsonSerializer.DeserializeAsync<Document>(stream, Wire, token);
        if (document?.ProductTree?.FullProductName is not { Length: > 0 } products ||
            document.Vulnerability is not { Length: > 0 } rows ||
            (document.DocumentTracking?.Identification?.ID?.Value is { } id && id != documentId)) return null;

        var names = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var p in products)
            if (StringProperty(p, "ProductID") is { Length: > 0 } key && !names.TryAdd(key, StringProperty(p, "Value")))
                names[key] = null;

        var facts = new Dictionary<string, WindowsKevAdvisory>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            var cve = StringProperty(row, "CVE")?.Trim().ToUpperInvariant();
            if (cve == null || !Cve.IsMatch(cve)) continue;
            if (!seen.Add(cve))
            {
                facts.Remove(cve);
                continue;
            }
            try
            {
                if (row.Deserialize<Vulnerability>() is { } vulnerability && Parse(cve, vulnerability, names, month) is { } fact)
                    facts.Add(cve, fact);
            }
            catch (JsonException)
            {
                // A malformed CVE cannot invalidate unrelated evidence in the same release.
            }
        }
        return new(facts.ToFrozenDictionary(StringComparer.Ordinal), document.DocumentTracking?.Identification?.ID?.Value == documentId);
    }

    private static string? StringProperty(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static WindowsKevAdvisory? Parse(string cve, Vulnerability row, Dictionary<string, string?> names, DateOnly month)
    {
        // CVRF ProductStatuses 3 = Known Affected, 4 = Known Not Affected.
        // A document-level CPE can carry a different release's revision or a wildcard.
        // Only a vendor fix (remediation 2) for this CVE and this exact product is evidence.
        if (row.ProductStatuses is not { Length: > 0 }) return null;
        var statuses = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var status in row.ProductStatuses)
        {
            if (status?.Type is not (3 or 4) || status.ProductID is not { Length: > 0 }) return null;
            foreach (var id in status.ProductID)
                if (string.IsNullOrWhiteSpace(id) || !statuses.TryAdd(id, status.Type == 4)) return null;
        }

        // A vendor fix with no scope, or one that contradicts the statuses, could otherwise
        // silently disappear from the channel comparison and turn an unknown into a verdict.
        var fixes = new Dictionary<string, List<Fix>>(StringComparer.Ordinal);
        foreach (var fix in row.Remediations ?? Array.Empty<Fix?>())
        {
            if (fix?.Type == null) return null;
            if (fix.Type != 2) continue;
            if (fix.ProductID is not { Length: > 0 }) return null;
            foreach (var id in fix.ProductID)
            {
                if (id == null || !statuses.TryGetValue(id, out var excluded) || excluded) return null;
                if (!fixes.TryGetValue(id, out var scoped)) fixes[id] = scoped = new List<Fix>();
                scoped.Add(fix);
            }
        }

        var components = (row.Notes ?? Array.Empty<Note?>()).OfType<Note>().Where(n => n.Type == 7);
        bool MatchesComponent(Regex component) =>
            row.Title?.Value is { } title && component.IsMatch(title.Trim())
            && components.All(n => (n.Title != null || n.Value != null)
                && (n.Title == null || component.IsMatch(n.Title.Trim()))
                && (n.Value == null || component.IsMatch(n.Value.Trim())));

        // Every tag must name an inbox component. A missing tag falls back to the title alone.
        bool InboxTags() =>
            row.Title?.Value is { } title && !OptionalComponentTitle.IsMatch(title) && components.Any()
            && components.All(n => (n.Title != null || n.Value != null)
                && (n.Title == null || InboxComponentTags.Contains(n.Title.Trim()))
                && (n.Value == null || InboxComponentTags.Contains(n.Value.Trim())));

        if (MatchesComponent(FrameworkComponent))
            return ParseFramework(cve, month, statuses, names, fixes);

        var products = ImmutableArray.CreateBuilder<WindowsKevProduct>();
        var edgeFixes = ImmutableArray.CreateBuilder<WindowsEdgeFix>();
        var edgeIncomplete = false;
        foreach (var (id, unaffected) in statuses)
        {
            if (!names.TryGetValue(id, out var name) || string.IsNullOrWhiteSpace(name)) return null;
            if (EdgeProduct.Match(name.Trim()) is { Success: true } edge)
            {
                if (unaffected) continue;
                // One conventional fix with a full four-part version per channel, or no verdict.
                var channel = edge.Groups[1].Success ? "extended" : "stable";
                var scopedEdge = fixes.GetValueOrDefault(id) ?? [];
                if (scopedEdge.Count == 1 && IsSecurityUpdate(scopedEdge[0]) &&
                    WindowsKevEvidence.ParseEdgeVersion(scopedEdge[0].FixedBuild?.Trim()) is { } fixedEdge &&
                    edgeFixes.All(f => f.Channel != channel))
                    edgeFixes.Add(new(channel, fixedEdge));
                else edgeIncomplete = true;
                continue;
            }
            if (Product(name.Trim()) is not { } product) continue;
            if (!fixes.TryGetValue(id, out var scoped))
            {
                products.Add(product with { KnownUnaffected = unaffected });
                continue;
            }

            foreach (var fix in scoped)
            {
                products.Add(product with
                {
                    FixedVersion = WindowsKevEvidence.ParseVersion(fix.FixedBuild?.Trim()),
                    Kb = Kb(fix),
                    Hotpatch = fix.SubType?.Contains("hotpatch", StringComparison.OrdinalIgnoreCase) == true
                });
            }
        }

        if (products.Count == 0 && edgeFixes.Count == 0 && !edgeIncomplete && statuses.Values.All(excluded => excluded)) return null;
        return new(cve, products.ToImmutable(), !MatchesComponent(OperatingSystemComponent) && !InboxTags())
        {
            EdgeFixes = edgeFixes.ToImmutable(),
            EdgeIncomplete = edgeIncomplete,
            IisOnly = MatchesComponent(IisComponent) && fixes.Values.All(scoped => scoped.All(f =>
                IsSecurityUpdate(f) || string.Equals(f.SubType?.Trim(), "Security Hotpatch Update", StringComparison.OrdinalIgnoreCase)))
        };
    }

    private static bool IsSecurityUpdate(Fix fix) =>
        string.Equals(fix.SubType?.Trim(), "Security Update", StringComparison.OrdinalIgnoreCase);

    private static string? Kb(Fix fix)
    {
        var match = KnowledgeBase.Match(fix.Description?.Value?.Trim() ?? "");
        return match.Success ? "KB" + match.Groups[1].Value : null;
    }

    private static WindowsKevAdvisory? ParseFramework(string cve, DateOnly month, Dictionary<string, bool> statuses,
        Dictionary<string, string?> names, Dictionary<string, List<Fix>> fixes)
    {
        var products = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new HashSet<WindowsFrameworkFix>();
        var ambiguous = new HashSet<(string Subject, string Kb)>();
        var unknownRelease = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in statuses.Keys)
        {
            if (!names.TryGetValue(id, out var name) || string.IsNullOrWhiteSpace(name) || !products.Add(name.Trim()))
                return null;
            if (!fixes.TryGetValue(id, out var scoped)) continue;

            // The same KB may cover several Windows releases. Within a release it must identify
            // one affected Framework product, with a single conventional security fix.
            var product = FrameworkProduct.Match(name.Trim());
            var subject = !product.Success ? null : product.Groups[3].Success
                ? "windows_server_" + product.Groups[3].Value
                : "windows_" + product.Groups[1].Value + "_" + product.Groups[2].Value.ToLowerInvariant();
            foreach (var fix in scoped)
            {
                if (Kb(fix) is not { } kb) continue;
                if (subject == null) unknownRelease.Add(kb);
                else if (scoped.Count != 1 || !IsSecurityUpdate(fix) || !candidates.Add(new(subject, kb, month)))
                    ambiguous.Add((subject, kb));
            }
        }
        // An unknown release could overlap any supported branch sharing the KB.
        candidates.RemoveWhere(f => unknownRelease.Contains(f.Kb) || ambiguous.Contains((f.SubjectKey, f.Kb)));
        return candidates.Count == 0 ? null : new WindowsKevAdvisory(cve, [], true)
        {
            FrameworkFixes = candidates.ToImmutableArray(),
            FrameworkIncomplete = candidates.Count != statuses.Values.Count(excluded => !excluded)
        };
    }

    private static WindowsKevProduct? Product(string name)
    {
        var desktop = Desktop.Match(name);
        if (desktop.Success)
        {
            var release = desktop.Groups[2].Value.ToLowerInvariant();
            var key = "windows_" + desktop.Groups[1].Value + (release.Length == 0 ? "" : "_" + release);
            var variant = desktop.Groups[3].Value.ToLowerInvariant() switch
            {
                "arm64-based" => "arm64",
                "x64-based" => "x64",
                _ => "x86"
            };
            return new(key, variant, null, null);
        }

        var server = Server.Match(name);
        if (server.Success)
        {
            var release = server.Groups[2].Value.ToLowerInvariant();
            var key = "windows_server_" + server.Groups[1].Value + (release.Length == 0 ? "" : "_" + release);
            return new(key, server.Groups[3].Success ? "core" : "server", null, null);
        }
        // An unfamiliar OS label must not be mistaken for a known non-Windows product.
        return name.Contains("Windows", StringComparison.OrdinalIgnoreCase)
            ? new("windows_unknown", "unknown", null, null) : null;
    }

    public void Dispose()
    {
        if (cache == null) _cache.Dispose();
    }

    private readonly record struct CacheKey(DateOnly Month);
    private sealed record Document(ProductTree? ProductTree, JsonElement[]? Vulnerability, Tracking? DocumentTracking);
    private sealed record Tracking(Identification? Identification);
    private sealed record Identification(Text? ID);
    private sealed record ProductTree(JsonElement[]? FullProductName);
    private sealed record Text(string? Value);
    private sealed record Vulnerability(Text? Title, Note?[]? Notes, Status?[]? ProductStatuses, Fix?[]? Remediations);
    private sealed record Note(int? Type, string? Title, string? Value);
    private sealed record Status(int? Type, string?[]? ProductID);
    private sealed record Fix(int? Type, string?[]? ProductID, Text? Description, string? SubType, string? FixedBuild);
}
