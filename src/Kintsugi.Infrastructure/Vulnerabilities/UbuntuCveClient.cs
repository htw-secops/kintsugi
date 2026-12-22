using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Infrastructure.Vulnerabilities;

/// <inheritdoc cref="IUbuntuCveClient" />
public partial class UbuntuCveClient : IUbuntuCveClient
{
    private const string BaseUrl = "https://ubuntu.com/security/cves/";

    /// <summary>The pseudo-release Ubuntu uses for the upstream project's own state. It is not
    /// something a host runs.</summary>
    private const string UpstreamRelease = "upstream";

    /// <summary>One CVE answers well under a megabyte; the cap only stops a runaway body.</summary>
    private const int MaxBytes = 4 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new() { AllowDuplicateProperties = false };
    private readonly HttpClient _httpClient;

    public UbuntuCveClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
        _httpClient.Timeout = TimeSpan.FromSeconds(15);
    }

    [GeneratedRegex(@"^CVE-\d{4}-\d{4,10}$", RegexOptions.CultureInvariant)]
    private static partial Regex CveIdPattern();

    public async Task<IReadOnlyList<UbuntuCveStatus>> GetAsync(string cveId, CancellationToken cancellationToken)
    {
        // The id goes into a URL path, so only a well-formed CVE id is ever sent.
        if (!CveIdPattern().IsMatch(cveId))
            throw new ArgumentException("Not a CVE identifier.", nameof(cveId));

        using var response = await _httpClient.GetAsync(BaseUrl + cveId + ".json", HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return [];
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxBytes) throw new InvalidOperationException("Ubuntu's CVE answer was too large.");
            buffer.Write(chunk, 0, read);
        }

        return Parse(buffer.ToArray());
    }

    /// <summary>Maps Ubuntu's JSON. Exposed for the fixture test, which parses a saved real response.</summary>
    public static IReadOnlyList<UbuntuCveStatus> Parse(byte[] json)
    {
        using var doc = JsonDocument.Parse(json.AsMemory(), new JsonDocumentOptions { MaxDepth = 16 });
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("packages", out var packages) || packages.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Ubuntu's CVE answer has no package list.");

        // One row per (package, release). Ubuntu lists a package once per pocket (security, esm...),
        // so a duplicate keeps a fix over an absence of one.
        var rows = new Dictionary<(string, string), UbuntuCveStatus>();
        foreach (var package in packages.EnumerateArray())
        {
            if (!package.TryGetProperty("name", out var nameElement) || nameElement.GetString() is not { Length: > 0 } name ||
                !package.TryGetProperty("statuses", out var statuses) || statuses.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var status in statuses.EnumerateArray())
            {
                var release = status.TryGetProperty("release_codename", out var r) ? r.GetString() : null;
                var state = status.TryGetProperty("status", out var s) ? s.GetString() : null;
                if (string.IsNullOrEmpty(release) || string.IsNullOrEmpty(state) || release == UpstreamRelease) continue;

                var description = status.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                var fixedVersion = state == "released" && !string.IsNullOrWhiteSpace(description) ? description!.Trim() : null;
                var row = new UbuntuCveStatus(Truncate(name, 255), Truncate(release, 32), Truncate(state, 32), fixedVersion is null ? null : Truncate(fixedVersion, 128));
                var key = (row.SourcePackage, row.Release);
                if (!rows.TryGetValue(key, out var existing) || (existing.Status != "released" && row.Status == "released"))
                    rows[key] = row;
            }
        }

        return rows.Values.ToList();
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}
