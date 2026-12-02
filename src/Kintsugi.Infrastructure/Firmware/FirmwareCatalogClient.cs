using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Infrastructure.Firmware;

/// <summary>
/// Reads the newest BIOS from each maker's own public catalog, which is what the maker's update tools read:
/// <list type="bullet">
/// <item><b>HP:</b> <c>ftp.ext.hp.com/pub/pcbios/&lt;board&gt;/&lt;board&gt;.xml</c>, one small file per baseboard
/// product (<c>8DEA</c>) listing every release (HP's Client Management Script Library reads the same file).</item>
/// <item><b>Lenovo:</b> <c>download.lenovo.com/catalog/&lt;MTM&gt;_Win11.xml</c>, the machine type's package list (what
/// Lenovo System Update reads), whose "BIOS UEFI" package descriptor carries the version.</item>
/// <item><b>Dell:</b> <c>downloads.dell.com/catalog/CatalogIndexPC.cab</c>, an index of per-model catalogs keyed by the
/// system SKU, then that model's cab. Not <c>CatalogPC.cab</c>, which stopped being updated in June 2026. The cabs are
/// unpacked with <c>bsdtar</c> (libarchive-tools in the runtime image).</item>
/// </list>
/// Nothing is installed from here. Windows Update installs what it offers on the device
/// (<c>clients/windows-agent/src/hardware_check.rs</c>), and for HP <see cref="GetBiosPackageAsync"/> also names the
/// SoftPaq that <c>MakerBiosMirror</c> mirrors for the repair ladder's maker BIOS step. Every answer, including "could not
/// tell", is kept for a day.
/// </summary>
public class FirmwareCatalogClient : IFirmwareCatalog
{
    private static readonly TimeSpan Keep = TimeSpan.FromDays(1);
    private static readonly TimeSpan KeepFailure = TimeSpan.FromHours(1);
    private const int MaxDownloadBytes = 32 * 1024 * 1024;

    private static readonly Regex Board = new("^[A-Za-z0-9]{2,8}$", RegexOptions.Compiled);

    private readonly HttpClient _http;
    private readonly FirmwareCatalogCache _cache;
    private readonly ILogger<FirmwareCatalogClient> _logger;

    public FirmwareCatalogClient(HttpClient http, FirmwareCatalogCache cache, ILogger<FirmwareCatalogClient> logger)
    {
        _http = http;
        _cache = cache;
        _logger = logger;
    }

    public async Task<FirmwareRelease?> GetLatestBiosAsync(string? manufacturer, string? board, CancellationToken cancellationToken)
    {
        var maker = Maker(manufacturer);
        var key = board?.Trim().ToUpperInvariant();
        // The board goes into a URL path, so it must be a plain token; anything else is "could not tell".
        if (maker is null || key is null || !Board.IsMatch(key))
        {
            return null;
        }

        var cacheKey = $"{maker}/{key}";
        if (_cache.TryGet<FirmwareRelease>(cacheKey, out var cached))
        {
            return cached;
        }

        FirmwareRelease? release = null;
        var ok = false;
        try
        {
            release = maker switch
            {
                "HP" => await HpAsync(key, cancellationToken),
                "Lenovo" => await LenovoAsync(key, cancellationToken),
                _ => await DellAsync(key, cancellationToken),
            };
            ok = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not read {Maker}'s BIOS catalog for {Board}", maker, key);
        }

        _cache.Set(cacheKey, release, ok ? Keep : KeepFailure);
        return release;
    }

    public async Task<FirmwarePackage?> GetBiosPackageAsync(string? manufacturer, string? board, CancellationToken cancellationToken)
    {
        var key = board?.Trim().ToUpperInvariant();
        if (Maker(manufacturer) != "HP" || key is null || !Board.IsMatch(key))
        {
            return null;
        }

        var cacheKey = $"HP-package/{key}";
        if (_cache.TryGet<FirmwarePackage>(cacheKey, out var cached))
        {
            return cached;
        }

        FirmwarePackage? package = null;
        var ok = false;
        try
        {
            package = await HpPackageAsync(key, cancellationToken);
            ok = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not read HP's reference catalog for {Board}", key);
        }

        _cache.Set(cacheKey, package, ok ? Keep : KeepFailure);
        return package;
    }

    public static string? Maker(string? manufacturer)
    {
        var m = (manufacturer ?? string.Empty).Trim().ToUpperInvariant();
        return m.StartsWith("HP", StringComparison.Ordinal) || m.StartsWith("HEWLETT", StringComparison.Ordinal) ? "HP"
            : m.StartsWith("LENOVO", StringComparison.Ordinal) ? "Lenovo"
            : m.StartsWith("DELL", StringComparison.Ordinal) ? "Dell"
            : null;
    }

    private async Task<FirmwareRelease?> HpAsync(string board, CancellationToken cancellationToken)
    {
        var xml = await GetTextAsync($"https://ftp.ext.hp.com/pub/pcbios/{board}/{board}.xml", cancellationToken);
        return xml is null ? null : FirmwareCatalogParsers.Hp(xml);
    }

    /// <summary>HP's reference catalog for the board, the one HP Image Assistant reads, newest Windows release first: every
    /// release's catalog lists the same BIOS SoftPaqs, and a board too new or too old for one has another. The address is
    /// lower-case or HP answers 404, and a wrong guess can also come back 200 with an HTML page, so only a cab is read.</summary>
    private async Task<FirmwarePackage?> HpPackageAsync(string board, CancellationToken cancellationToken)
    {
        var id = board.ToLowerInvariant();
        foreach (var release in HpWindowsReleases)
        {
            var cab = await GetBytesAsync($"https://hpia.hpcloud.hp.com/ref/{id}/{id}_64_11.0.{release}.cab", cancellationToken);
            if (cab is { Length: > 4 } && cab[0] == 'M' && cab[1] == 'S' && cab[2] == 'C' && cab[3] == 'F')
            {
                return FirmwareCatalogParsers.HpBiosPackage(FirmwareCatalogParsers.DecodeXml(await ExtractCabAsync(cab, cancellationToken)), board);
            }
        }

        return null;
    }

    // shortcut: a fixed list of Windows 11 releases; add the next one when HP publishes catalogs for it.
    private static readonly string[] HpWindowsReleases = ["26h2", "25h2", "24h2", "23h2"];

    private async Task<FirmwareRelease?> LenovoAsync(string mtm, CancellationToken cancellationToken)
    {
        var catalog = await GetTextAsync($"https://download.lenovo.com/catalog/{mtm}_Win11.xml", cancellationToken)
            ?? await GetTextAsync($"https://download.lenovo.com/catalog/{mtm}_Win10.xml", cancellationToken);
        var location = catalog is null ? null : FirmwareCatalogParsers.LenovoBiosLocation(catalog);
        // The descriptor's address comes from Lenovo's catalog, so it is held to Lenovo's own download host.
        if (location is null || !Uri.TryCreate(location, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.Host != "download.lenovo.com")
        {
            return null;
        }

        var descriptor = await GetTextAsync(uri.ToString(), cancellationToken);
        return descriptor is null ? null : FirmwareCatalogParsers.LenovoPackage(descriptor);
    }

    private async Task<FirmwareRelease?> DellAsync(string systemId, CancellationToken cancellationToken)
    {
        var index = await _cache.GetDellIndexAsync(async () =>
        {
            var bytes = await GetBytesAsync("https://downloads.dell.com/catalog/CatalogIndexPC.cab", cancellationToken);
            return bytes is null ? null : FirmwareCatalogParsers.DecodeXml(await ExtractCabAsync(bytes, cancellationToken));
        });
        var path = index is null ? null : FirmwareCatalogParsers.DellManifestPath(index, systemId);
        if (path is null || path.Contains("..", StringComparison.Ordinal) || path.StartsWith('/'))
        {
            return null;
        }

        var cab = await GetBytesAsync($"https://downloads.dell.com/{path}", cancellationToken);
        return cab is null ? null : FirmwareCatalogParsers.DellBios(FirmwareCatalogParsers.DecodeXml(await ExtractCabAsync(cab, cancellationToken)), systemId);
    }

    private async Task<string?> GetTextAsync(string url, CancellationToken cancellationToken)
    {
        var bytes = await GetBytesAsync(url, cancellationToken);
        return bytes is null ? null : FirmwareCatalogParsers.DecodeXml(bytes);
    }

    private async Task<byte[]?> GetBytesAsync(string url, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            // A board the maker does not list answers 404: that is "could not tell", not a failure to retry soon.
            return null;
        }

        if (response.Content.Headers.ContentLength > MaxDownloadBytes)
        {
            throw new InvalidOperationException($"{url} is larger than {MaxDownloadBytes / 1024 / 1024} MB.");
        }

        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxDownloadBytes)
            {
                throw new InvalidOperationException($"{url} is larger than {MaxDownloadBytes / 1024 / 1024} MB.");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    /// <summary>The one file in a Dell catalog cab, by <c>bsdtar -xOf</c>. No shell: the arguments are a fixed flag and a
    /// temporary file this method named.</summary>
    private static async Task<byte[]> ExtractCabAsync(byte[] cab, CancellationToken cancellationToken)
    {
        var path = Path.Combine(Path.GetTempPath(), $"kintsugi-{Guid.NewGuid():N}.cab");
        await File.WriteAllBytesAsync(path, cab, cancellationToken);
        try
        {
            var start = new ProcessStartInfo("bsdtar") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            start.ArgumentList.Add("-xOf");
            start.ArgumentList.Add(path);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("bsdtar did not start.");
            using var output = new MemoryStream();
            var copy = process.StandardOutput.BaseStream.CopyToAsync(output, cancellationToken);
            var errors = process.StandardError.ReadToEndAsync(cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            await process.WaitForExitAsync(timeout.Token);
            await copy;
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException($"bsdtar exited {process.ExitCode}: {(await errors).Trim()}");
            }

            return output.ToArray();
        }
        finally
        {
            File.Delete(path);
        }
    }
}

/// <summary>Singleton: the day-long answers, and Dell's index (4.5 MB of XML, the same for every Dell).</summary>
public class FirmwareCatalogCache
{
    private readonly ConcurrentDictionary<string, (object? Answer, DateTimeOffset Until)> _answers = new();
    private readonly SemaphoreSlim _dellLock = new(1, 1);
    private (string? Xml, DateTimeOffset Until) _dellIndex;

    public bool TryGet<T>(string key, out T? answer) where T : class
    {
        if (_answers.TryGetValue(key, out var entry) && entry.Until > DateTimeOffset.UtcNow)
        {
            answer = entry.Answer as T;
            return true;
        }

        answer = null;
        return false;
    }

    public void Set(string key, object? answer, TimeSpan keep) => _answers[key] = (answer, DateTimeOffset.UtcNow + keep);

    public async Task<string?> GetDellIndexAsync(Func<Task<string?>> load)
    {
        await _dellLock.WaitAsync();
        try
        {
            if (_dellIndex.Xml is null || _dellIndex.Until <= DateTimeOffset.UtcNow)
            {
                _dellIndex = (await load(), DateTimeOffset.UtcNow.AddDays(1));
            }

            return _dellIndex.Xml;
        }
        finally
        {
            _dellLock.Release();
        }
    }
}

/// <summary>The four catalog shapes, split out so they can be tested against saved samples.</summary>
public static class FirmwareCatalogParsers
{
    /// <summary>HP: <c>&lt;BIOS&gt;&lt;Rel Ver="01.05.04" Date="2026-08-13" …/&gt;…</c>, newest by date.</summary>
    public static FirmwareRelease? Hp(string xml)
    {
        var newest = Parse(xml).Descendants("Rel")
            .Select(r => (Ver: (string?)r.Attribute("Ver"), Date: Date((string?)r.Attribute("Date"))))
            .Where(r => !string.IsNullOrWhiteSpace(r.Ver))
            .OrderByDescending(r => r.Date)
            .FirstOrDefault();
        return newest.Ver is null ? null : new FirmwareRelease(newest.Ver.Trim(), newest.Date, "HP");
    }

    /// <summary>HP's reference catalog: the newest <c>UpdateInfo</c> in "BIOS - System Firmware", with the SoftPaq's address
    /// (written without a scheme, <c>ftp.hp.com/pub/softpaq/…</c>), SHA-256 and size. An entry missing any of those, or whose
    /// board, version or hash will not go into a file name, is not a package.</summary>
    public static FirmwarePackage? HpBiosPackage(string xml, string board)
    {
        var newest = Parse(xml).Descendants("UpdateInfo")
            .Where(u => string.Equals(u.Element("Category")?.Value.Trim(), "BIOS - System Firmware", StringComparison.OrdinalIgnoreCase))
            .Select(u => new
            {
                Version = u.Element("Version")?.Value.Trim() ?? "",
                Url = u.Element("Url")?.Value.Trim() ?? "",
                Sha256 = u.Element("SHA256")?.Value.Trim().ToLowerInvariant() ?? "",
                Size = long.TryParse(u.Element("Size")?.Value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var size) ? size : 0,
                Released = Date(u.Element("DateReleased")?.Value),
                Name = u.Element("Id")?.Value.Trim() ?? "",
            })
            .Where(p => p.Url.Length > 0 && p.Size > 0 && Kintsugi.Application.MakerBios.MakerBiosRules.IsWellFormed(board, p.Version, p.Sha256))
            .OrderByDescending(p => VersionKey(p.Version))
            .FirstOrDefault();
        if (newest is null)
        {
            return null;
        }

        var url = newest.Url.Contains("://", StringComparison.Ordinal) ? newest.Url : "https://" + newest.Url;
        return new FirmwarePackage("HP", board, newest.Version, newest.Released, url, newest.Sha256, newest.Size, newest.Name);
    }

    /// <summary>Lenovo's machine-type catalog: the location of the package whose category is "BIOS UEFI".</summary>
    public static string? LenovoBiosLocation(string xml) =>
        Parse(xml).Descendants("package")
            .Where(p => string.Equals(p.Element("category")?.Value.Trim(), "BIOS UEFI", StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Element("location")?.Value.Trim())
            .FirstOrDefault(l => !string.IsNullOrEmpty(l));

    /// <summary>Lenovo's package descriptor: <c>&lt;Package version="1.53"&gt;…&lt;ReleaseDate&gt;2026-11-20&lt;/ReleaseDate&gt;</c>.</summary>
    public static FirmwareRelease? LenovoPackage(string xml)
    {
        var package = Parse(xml).Root;
        var version = (string?)package?.Attribute("version");
        return string.IsNullOrWhiteSpace(version) ? null : new FirmwareRelease(version.Trim(), Date(package!.Element("ReleaseDate")?.Value), "Lenovo");
    }

    /// <summary>Dell's index: the path of the model catalog whose supported systems include this system SKU.</summary>
    public static string? DellManifestPath(string xml, string systemId) =>
        Parse(xml).Descendants("GroupManifest")
            .Where(g => g.Descendants("Model").Any(m => string.Equals((string?)m.Attribute("systemID"), systemId, StringComparison.OrdinalIgnoreCase)))
            .Select(g => (string?)g.Element("ManifestInformation")?.Attribute("path"))
            .FirstOrDefault(p => !string.IsNullOrEmpty(p));

    /// <summary>Dell's model catalog: the newest software component of type BIOS that names this system SKU.</summary>
    public static FirmwareRelease? DellBios(string xml, string systemId)
    {
        var newest = Parse(xml).Descendants("SoftwareComponent")
            .Where(c => string.Equals((string?)c.Element("ComponentType")?.Attribute("value"), "BIOS", StringComparison.OrdinalIgnoreCase))
            .Where(c => c.Descendants("Model").Any(m => string.Equals((string?)m.Attribute("systemID"), systemId, StringComparison.OrdinalIgnoreCase)))
            .Select(c => (Ver: (string?)c.Attribute("vendorVersion"), Date: Date((string?)c.Attribute("releaseDate"))))
            .Where(c => !string.IsNullOrWhiteSpace(c.Ver))
            .OrderByDescending(c => VersionKey(c.Ver!))
            .ThenByDescending(c => c.Date)
            .FirstOrDefault();
        return newest.Ver is null ? null : new FirmwareRelease(newest.Ver.Trim(), newest.Date, "Dell");
    }

    /// <summary>Dell writes its catalogs in UTF-16 with a byte-order mark; HP and Lenovo in UTF-8 (Lenovo's with one).</summary>
    public static string DecodeXml(byte[] bytes)
    {
        if (bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF)))
        {
            return (bytes[0] == 0xFF ? Encoding.Unicode : Encoding.BigEndianUnicode).GetString(bytes, 2, bytes.Length - 2);
        }

        var text = Encoding.UTF8.GetString(bytes);
        return text.Length > 0 && text[0] == '﻿' ? text[1..] : text;
    }

    /// <summary>No DTD and no external entities: the catalog is somebody else's text.</summary>
    private static XDocument Parse(string xml)
    {
        using var reader = System.Xml.XmlReader.Create(new StringReader(xml), new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null });
        return XDocument.Load(reader);
    }

    private static DateOnly? Date(string? text) =>
        DateOnly.TryParse(text?.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date
        : DateTime.TryParse(text?.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateTime) ? DateOnly.FromDateTime(dateTime)
        : null;

    private static string VersionKey(string version) =>
        string.Join('.', version.Split('.', '-').Select(p => int.TryParse(p, out var n) ? n.ToString("D6", CultureInfo.InvariantCulture) : p.PadLeft(6, '0')));
}
