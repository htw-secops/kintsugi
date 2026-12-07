using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.DeviceReport;
using Kintsugi.Application.MakerBios;
using Kintsugi.Infrastructure.Storage;

namespace Kintsugi.Infrastructure.Firmware;

/// <summary>
/// Keeps Kintsugi's copies of the makers' BIOS packages under <c>&lt;AgentPackages:Directory&gt;/maker-bios/</c>: the
/// packages and <c>packages.json</c> saying what is on offer. See <see cref="IMakerBiosPackages"/> for why it exists. Files
/// rather than rows, like <c>WindowsRepairMediaMirror</c>: the package has to be on the volume anyway, and the two cannot
/// then disagree.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Downloaded when the repair ladder needs it, not on a timer.</strong> The investigation pass asks
/// <see cref="PrepareAsync"/> only for a device whose next step is the maker BIOS, and a package is tens of megabytes, so
/// the pass waits for it. No job file and no background service: there is nothing to resume.
/// </para>
/// <para>
/// <strong>Signed after it checks out, with no person in between.</strong> The bytes must hash to the SHA-256 in HP's own
/// catalog before this server signs (maker, board, version, hash). The agent then checks that signature, its own board,
/// the hash, and HP's Authenticode signature before it runs anything. One package per board: a newer one replaces it.
/// </para>
/// </remarks>
public class MakerBiosMirror : IMakerBiosPackages
{
    private const string PackagesFileName = "packages.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // One download at a time, with the list read and written under it. Held through a download, which is a minute at most.
    private static readonly SemaphoreSlim Lock = new(1, 1);

    private readonly HttpClient _httpClient;
    private readonly IFirmwareCatalog _catalog;
    private readonly IArtifactSigningService _signing;
    private readonly ILogger<MakerBiosMirror> _logger;
    private readonly string _root;

    /// <summary>How long one download may take: the client has no timeout of its own, so it follows redirects by hand.</summary>
    public TimeSpan DownloadDeadline { get; init; } = TimeSpan.FromMinutes(10);

    public MakerBiosMirror(
        HttpClient httpClient, IFirmwareCatalog catalog, IArtifactSigningService signing, IConfiguration configuration, ILogger<MakerBiosMirror> logger)
    {
        _httpClient = httpClient;
        _catalog = catalog;
        _signing = signing;
        _logger = logger;
        _root = Path.Combine(configuration["AgentPackages:Directory"] ?? "/data/agent-packages", "maker-bios");
    }

    public async Task<MakerBiosReadiness> PrepareAsync(
        string? manufacturer, string? board, string? installedBios, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var readiness = await TryPrepareAsync(manufacturer, board, installedBios, now, cancellationToken);
        _logger.LogInformation("Maker BIOS for {Manufacturer} board {Board}: {Reason}", manufacturer, board, readiness.Reason);
        return readiness;
    }

    private async Task<MakerBiosReadiness> TryPrepareAsync(
        string? manufacturer, string? board, string? installedBios, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (FirmwareCatalogClient.Maker(manufacturer) != "HP")
        {
            return NotReady("Kintsugi installs the maker's BIOS on HP devices only.");
        }

        var latest = await _catalog.GetLatestBiosAsync(manufacturer, board, cancellationToken);
        var check = BiosCurrency.Judge(installedBios, latest);
        if (check.Verdict != "Behind")
        {
            return NotReady(check.Verdict == "Current" ? "The BIOS is already HP's newest." : "Kintsugi could not tell whether the BIOS is HP's newest.");
        }

        var package = await _catalog.GetBiosPackageAsync(manufacturer, board, cancellationToken);
        if (package is null)
        {
            return NotReady($"HP's catalog has no BIOS package for board {board}.");
        }

        // The newest release, never an older package: HP lists a release in its BIOS catalog a few days before its SoftPaq.
        if (package.Version != latest!.Version)
        {
            return NotReady($"HP's newest BIOS, {latest.Version}, has no package yet (the newest package is {package.Version}).");
        }

        if (package.Released is not { } released)
        {
            return NotReady($"HP's catalog gives no release date for {package.Name}, so Kintsugi cannot tell whether it is {MakerBiosRules.Soak.TotalDays:0} days old.");
        }

        if (now.UtcDateTime < released.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) + MakerBiosRules.Soak)
        {
            return NotReady($"HP released {package.Name} ({package.Version}) on {released:yyyy-MM-dd}; Kintsugi waits {MakerBiosRules.Soak.TotalDays:0} days before installing a BIOS.");
        }

        if (!Uri.TryCreate(package.Url, UriKind.Absolute, out var url) || !MakerBiosRules.IsAllowed(url))
        {
            return NotReady($"HP's catalog names {package.Url}, which is not one of HP's download hosts.");
        }

        if (package.Size > MakerBiosRules.MaxBytes)
        {
            return NotReady($"HP's catalog says {package.Name} is {package.Size / 1024 / 1024} MB, more than a BIOS package should be.");
        }

        await Lock.WaitAsync(cancellationToken);
        try
        {
            var packages = await ReadAsync(cancellationToken);
            if (packages.FirstOrDefault(p => p.Maker == package.Maker && p.Board == package.Board && p.Sha256 == package.Sha256) is { } have)
            {
                return new MakerBiosReadiness(have, $"{package.Name} ({package.Version}) is ready.");
            }

            var fileName = MakerBiosRules.FileName(package.Maker, package.Board, package.Version, package.Sha256);
            var partial = Path.Combine(_root, fileName + ".partial");
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(DownloadDeadline);
                long size;
                try
                {
                    size = await DownloadAsync(url, package.Sha256, partial, deadline.Token);
                }
                catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException($"it took longer than {DownloadDeadline.TotalMinutes:0} minutes", ex);
                }

                var signature = _signing.Sign(MakerBiosRules.CanonicalText(package.Maker, package.Board, package.Version, package.Sha256))
                    ?? throw new InvalidOperationException("this server could not sign it");
                File.Move(partial, Path.Combine(_root, fileName), overwrite: true);
                var mirrored = new MakerBiosPackage(
                    fileName, package.Maker, package.Board, package.Version, package.Sha256, size, signature, $"{package.Name} from {url}", now);
                packages = packages
                    .Where(p => !(p.Maker == mirrored.Maker && p.Board == mirrored.Board))
                    .Append(mirrored)
                    .OrderBy(p => p.FileName, StringComparer.Ordinal)
                    .ToList();
                await WriteAsync(packages, cancellationToken);
                DeleteUnlisted(packages);
                return new MakerBiosReadiness(mirrored, $"Downloaded {package.Name} ({package.Version}) from HP, checked it against HP's SHA-256 and signed it.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                File.Delete(partial);
                return NotReady($"Downloading {package.Name} ({package.Version}) from HP failed: {ex.Message}");
            }
        }
        finally
        {
            Lock.Release();
        }
    }

    public async Task<IReadOnlyList<MakerBiosPackage>> GetOfferedAsync(CancellationToken cancellationToken)
    {
        List<MakerBiosPackage> packages;
        await Lock.WaitAsync(cancellationToken);
        try
        {
            packages = await ReadAsync(cancellationToken);
        }
        finally
        {
            Lock.Release();
        }

        var offered = new List<MakerBiosPackage>();
        foreach (var package in packages)
        {
            // A release the maker withdrew, or a catalog that cannot be read, is not offered: never "current" by default.
            if ((await _catalog.GetLatestBiosAsync(package.Maker, package.Board, cancellationToken))?.Version == package.Version)
            {
                offered.Add(package);
            }
        }

        return offered;
    }

    public async Task<Stream?> OpenFileAsync(string fileName, CancellationToken cancellationToken)
    {
        if (!(await GetOfferedAsync(cancellationToken)).Any(p => string.Equals(p.FileName, fileName, StringComparison.Ordinal)))
        {
            return null;
        }

        try
        {
            return File.OpenRead(Path.Combine(_root, AgentPackageFileStorage.RequireBareName(fileName, nameof(fileName))));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static MakerBiosReadiness NotReady(string reason) => new(null, reason);

    /// <summary>Streams the package to <paramref name="destination"/>, hashing as it goes, and returns its size. Redirects
    /// are followed by hand and only to HP's hosts (the client follows none itself), and the body is cut off at
    /// <see cref="MakerBiosRules.MaxBytes"/> whatever its headers said.</summary>
    private async Task<long> DownloadAsync(Uri url, string expectedSha256, string destination, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_root);
        var current = url;
        for (var hop = 0; ; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                if (hop >= 3 || !MakerBiosRules.IsAllowed(next))
                {
                    throw new InvalidOperationException($"HP's link redirected to {next.Host}, which is not one of HP's download hosts.");
                }

                current = next;
                continue;
            }

            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw new InvalidOperationException($"HP answered HTTP {(int)response.StatusCode}.");
            }

            if (response.Content.Headers.ContentLength > MakerBiosRules.MaxBytes)
            {
                throw new InvalidOperationException($"it is larger than {MakerBiosRules.MaxBytes / 1024 / 1024} MB.");
            }

            using var sha256 = SHA256.Create();
            long size = 0;
            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var file = File.Create(destination))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    size += read;
                    if (size > MakerBiosRules.MaxBytes)
                    {
                        throw new InvalidOperationException($"it is larger than {MakerBiosRules.MaxBytes / 1024 / 1024} MB.");
                    }

                    sha256.TransformBlock(buffer, 0, read, null, 0);
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
            }

            sha256.TransformFinalBlock([], 0, 0);
            var actual = Convert.ToHexString(sha256.Hash!).ToLowerInvariant();
            if (actual != expectedSha256)
            {
                throw new InvalidOperationException($"the file does not match the SHA-256 in HP's catalog ({actual}, expected {expectedSha256}).");
            }

            return size;
        }
    }

    /// <summary>Deletes every package file nothing lists, including one a stopped download left part-way.</summary>
    private void DeleteUnlisted(IReadOnlyList<MakerBiosPackage> packages)
    {
        var listed = packages.Select(p => p.FileName).ToHashSet(StringComparer.Ordinal);
        foreach (var file in Directory.GetFiles(_root))
        {
            var name = Path.GetFileName(file);
            if (name != PackagesFileName && !listed.Contains(name))
            {
                File.Delete(file);
            }
        }
    }

    private async Task<List<MakerBiosPackage>> ReadAsync(CancellationToken cancellationToken)
    {
        var path = Path.Combine(_root, PackagesFileName);
        if (!File.Exists(path))
        {
            return [];
        }

        // A damaged list reads as nothing, as the repair media's does: the next download writes a new one.
        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<List<MakerBiosPackage>>(stream, Json, cancellationToken) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private async Task WriteAsync(List<MakerBiosPackage> packages, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_root);
        var temporary = Path.Combine(_root, PackagesFileName + ".tmp");
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(packages, Json), cancellationToken);
        File.Move(temporary, Path.Combine(_root, PackagesFileName), overwrite: true);
    }
}
