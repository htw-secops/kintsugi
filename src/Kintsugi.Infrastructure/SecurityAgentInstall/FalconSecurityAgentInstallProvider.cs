using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.SecurityAgentInstall;

/// <summary>
/// CrowdStrike Falcon as an <see cref="ISecurityAgentInstallProvider"/>: the sensor installer from the Sensor Download
/// API, the customer id (CCID) and a check that a device is in the Hosts API. Everything is a GET (plus the OAuth token
/// POST), and the API client needs only "Sensor Download: Read" and "Hosts: Read" on top of what the findings sync uses.
/// </summary>
/// <remarks>
/// <para>It reads the same client id and secret as <see cref="FalconSettings"/>, on every call, so a rotation takes
/// effect at once. Nothing here puts the secret, the token or the customer id into a message or a log line. Redirects
/// are not followed (see <c>DependencyInjection</c>), so the secret reaches the configured https address and nothing else.</para>
/// <para><b>Not confirmed against the live API:</b> the endpoint paths, the filter and the field names (<c>sha256</c>,
/// <c>file_type</c>, <c>os</c>, <c>os_version</c>, <c>file_size</c>) were written from Falcon's documentation, and the
/// tests use synthetic responses shaped like it. How Falcon names Linux distributions and versions in <c>os</c> and
/// <c>os_version</c> is matched loosely by <see cref="LinuxOsTokens"/>; a distribution that does not match is reported, never guessed at.</para>
/// </remarks>
public partial class FalconSecurityAgentInstallProvider : ISecurityAgentInstallProvider
{
    public const string ProviderId = "crowdstrike_falcon";
    public const long MaxResponseBytes = 8L * 1024 * 1024;

    // Distribution id (os-release ID) -> words Falcon's "os" field may hold, lower case.
    internal static readonly IReadOnlyDictionary<string, string[]> LinuxOsTokens = new Dictionary<string, string[]>
    {
        ["ubuntu"] = ["ubuntu"],
        ["debian"] = ["debian"],
        ["rhel"] = ["rhel", "red hat", "centos", "oracle"],
        ["centos"] = ["rhel", "red hat", "centos", "oracle"],
        ["rocky"] = ["rhel", "red hat", "centos", "oracle", "rocky"],
        ["almalinux"] = ["rhel", "red hat", "centos", "oracle", "alma"],
        ["ol"] = ["rhel", "red hat", "centos", "oracle"],
        ["amzn"] = ["amazon"],
        ["sles"] = ["sles", "suse"],
    };

    private readonly HttpClient _http;
    private readonly IFalconSettingsRepository _settings;

    public FalconSecurityAgentInstallProvider(HttpClient http, IFalconSettingsRepository settings)
    {
        _http = http;
        _settings = settings;
    }

    public string Id => ProviderId;

    public async Task<InstallerOffer?> FindInstallerAsync(InstallerQuery query, CancellationToken cancellationToken)
    {
        var platform = query.Platform switch { "Windows" => "windows", "macOS" => "mac", "Linux" => "linux", _ => throw new ExternalServiceException("Unsupported platform.") };
        var filter = $"platform:'{platform}'+version:'{query.Version}'";
        using var doc = await GetJsonAsync($"/sensors/combined/installers/v2?filter={Uri.EscapeDataString(filter)}&limit=500", cancellationToken);
        var resources = Resources(doc.RootElement);
        if (resources.Count == 0)
        {
            throw new ExternalServiceException($"Falcon has no sensor installer at the pinned version for {query.Platform}. Check the version in the install policy.");
        }

        foreach (var r in resources)
        {
            var kind = (Str(r, "file_type") ?? "").ToLowerInvariant();
            if (!Fits(query, platform, kind, Str(r, "os") ?? "", Str(r, "os_version") ?? "", Str(r, "name") ?? "", Str(r, "description") ?? ""))
            {
                continue;
            }

            var sha = Str(r, "sha256");
            if (sha is null || sha.Length != 64 || !sha.All(char.IsAsciiHexDigit) || !r.TryGetProperty("file_size", out var size) || !size.TryGetInt64(out var bytes)
                || bytes <= 0 || bytes > ISecurityAgentInstallProvider.MaxInstallerBytes)
            {
                continue;
            }

            return new InstallerOffer(query.Version, kind, Str(r, "name") ?? $"sensor.{kind}", sha.ToLowerInvariant(), bytes);
        }

        return null;
    }

    /// <summary>Whether one installer in Falcon's list is the one for this device. Pure, so it is tested without the API.</summary>
    internal static bool Fits(InstallerQuery q, string platform, string kind, string os, string osVersion, string name, string description)
    {
        if (platform == "windows")
        {
            return kind == "exe" && q.Architecture == "x64";
        }

        if (platform == "mac")
        {
            return kind == "pkg";
        }

        if (kind != q.PackageFormat || q.DistroId is null || !LinuxOsTokens.TryGetValue(q.DistroId, out var tokens))
        {
            return false;
        }

        var osLower = os.ToLowerInvariant();
        if (!tokens.Any(osLower.Contains))
        {
            return false;
        }

        var text = $"{os} {osVersion} {name} {description}".ToLowerInvariant();
        var arm = text.Contains("arm64") || text.Contains("aarch64") || text.Contains("graviton");
        if (arm != (q.Architecture == "arm64"))
        {
            return false;
        }

        var major = q.DistroVersion?.Split('.', '-')[0];
        return !string.IsNullOrEmpty(major) && DigitRuns().Matches(osVersion).Any(m => m.Value == major);
    }

    [GeneratedRegex("[0-9]+")]
    private static partial Regex DigitRuns();

    public async Task<Stream> OpenInstallerAsync(string sha256, CancellationToken cancellationToken)
    {
        if (sha256.Length != 64 || !sha256.All(char.IsAsciiHexDigit))
        {
            throw new ExternalServiceException("That is not an installer hash.");
        }

        var root = await RootAsync(cancellationToken);
        var token = await TokenAsync(root, cancellationToken);
        var request = Get(root, $"/sensors/entities/download-installer/v2?id={sha256}", token);
        HttpResponseMessage? response = null;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new ExternalServiceException(Describe(response.StatusCode, "Falcon refused the installer download: check the API client has the Sensor Download read scope"));
            }

            if (response.Content.Headers.ContentLength > ISecurityAgentInstallProvider.MaxInstallerBytes)
            {
                throw new ExternalServiceException("The installer is larger than the limit.");
            }

            return new BoundedStream(await response.Content.ReadAsStreamAsync(cancellationToken), response, request, ISecurityAgentInstallProvider.MaxInstallerBytes);
        }
        catch (HttpRequestException ex)
        {
            response?.Dispose();
            request.Dispose();
            throw new ExternalServiceException($"Falcon could not be reached ({ex.HttpRequestError}).");
        }
        catch
        {
            response?.Dispose();
            request.Dispose();
            throw;
        }
    }

    public async Task<string> GetCustomerIdAsync(CancellationToken cancellationToken)
    {
        using var doc = await GetJsonAsync("/sensors/queries/installers/ccid/v1", cancellationToken);
        var ccid = Resources(doc.RootElement).Select(r => r.ValueKind == JsonValueKind.String ? r.GetString() : null).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
        return ccid is not null && ccid.Length <= 128 && ccid.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
            ? ccid
            : throw new ExternalServiceException("Falcon returned no customer id.");
    }

    public async Task<bool> DeviceExistsAsync(string deviceId, CancellationToken cancellationToken)
    {
        if (deviceId.Length is 0 or > 128 || !deviceId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            return false;
        }

        var root = await RootAsync(cancellationToken);
        var token = await TokenAsync(root, cancellationToken);
        try
        {
            using var request = Get(root, $"/devices/entities/devices/v2?ids={Uri.EscapeDataString(deviceId)}", token);
            using var response = await _http.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return false;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new ExternalServiceException(Describe(response.StatusCode, "Falcon refused the host lookup: check the API client has the Hosts read scope"));
            }

            using var doc = JsonDocument.Parse(await ReadBodyAsync(response, cancellationToken));
            return Resources(doc.RootElement).Count > 0;
        }
        catch (HttpRequestException ex)
        {
            throw new ExternalServiceException($"Falcon could not be reached ({ex.HttpRequestError}).");
        }
        catch (JsonException)
        {
            throw new ExternalServiceException("Falcon answered with something that is not the expected JSON.");
        }
    }

    private async Task<Uri> RootAsync(CancellationToken cancellationToken)
    {
        var settings = await _settings.GetAsync(cancellationToken);
        if (settings is null || !settings.IsConfigured)
        {
            throw new ExternalServiceException("Falcon is not set up: save the API client ID and secret first.");
        }

        var baseUrl = settings.ApiBaseUrl ?? FalconSettings.DefaultApiBaseUrl;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var root) || root.Scheme != Uri.UriSchemeHttps)
        {
            throw new ExternalServiceException("The Falcon API base URL is not an absolute https:// URL, so nothing was sent.");
        }

        // Checked again here, not only when it is saved: this client secret and the installer this API names both go where
        // the address points, and a value saved before the allowlist or written into the database would otherwise be used.
        return FalconSettings.IsCrowdStrikeApi(root)
            ? root
            : throw new ExternalServiceException("The Falcon API base URL is not one of CrowdStrike's API hosts, so nothing was sent.");
    }

    private async Task<string> TokenAsync(Uri root, CancellationToken cancellationToken)
    {
        var settings = (await _settings.GetAsync(cancellationToken))!;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(root, "/oauth2/token"))
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["client_id"] = settings.ClientId!, ["client_secret"] = settings.ClientSecret! }),
            };
            using var response = await _http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new ExternalServiceException(Describe(response.StatusCode, "Falcon refused the API client: check the client ID and secret"));
            }

            using var doc = JsonDocument.Parse(await ReadBodyAsync(response, cancellationToken));
            var token = doc.RootElement.TryGetProperty("access_token", out var t) ? t.GetString() : null;
            return string.IsNullOrEmpty(token) ? throw new ExternalServiceException("Falcon returned no access token.") : token;
        }
        catch (HttpRequestException ex)
        {
            throw new ExternalServiceException($"Falcon could not be reached ({ex.HttpRequestError}).");
        }
        catch (JsonException)
        {
            throw new ExternalServiceException("Falcon answered with something that is not the expected JSON.");
        }
    }

    private async Task<JsonDocument> GetJsonAsync(string pathAndQuery, CancellationToken cancellationToken)
    {
        var root = await RootAsync(cancellationToken);
        var token = await TokenAsync(root, cancellationToken);
        try
        {
            using var request = Get(root, pathAndQuery, token);
            using var response = await _http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new ExternalServiceException(Describe(response.StatusCode, "Falcon refused the request: check the API client has the Sensor Download read scope"));
            }

            return JsonDocument.Parse(await ReadBodyAsync(response, cancellationToken));
        }
        catch (HttpRequestException ex)
        {
            throw new ExternalServiceException($"Falcon could not be reached ({ex.HttpRequestError}).");
        }
        catch (JsonException)
        {
            throw new ExternalServiceException("Falcon answered with something that is not the expected JSON.");
        }
    }

    private static HttpRequestMessage Get(Uri root, string pathAndQuery, string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri(root, pathAndQuery));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static string Describe(HttpStatusCode status, string hint) =>
        status == HttpStatusCode.TooManyRequests ? "Falcon rate-limited the request (HTTP 429)." : $"{hint} (HTTP {(int)status}).";

    private static async Task<string> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken) =>
        response.Content.Headers.ContentLength > MaxResponseBytes
            ? throw new ExternalServiceException("Falcon's answer is larger than the limit.")
            : await response.Content.ReadAsStringAsync(cancellationToken);

    private static List<JsonElement> Resources(JsonElement root) =>
        root.TryGetProperty("resources", out var r) && r.ValueKind == JsonValueKind.Array ? r.EnumerateArray().ToList() : [];

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>Passes the vendor's bytes through, refuses to give more than the limit, and lets go of the response when disposed.</summary>
    private sealed class BoundedStream : Stream
    {
        private readonly Stream _inner;
        private readonly IDisposable[] _owned;
        private readonly long _limit;
        private long _read;

        public BoundedStream(Stream inner, HttpResponseMessage response, HttpRequestMessage request, long limit)
        {
            _inner = inner;
            _owned = [inner, response, request];
            _limit = limit;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Count(_inner.Read(buffer, offset, count));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Count(await _inner.ReadAsync(buffer, cancellationToken));

        private int Count(int n)
        {
            _read += n;
            return _read > _limit ? throw new ExternalServiceException("The installer is larger than the limit.") : n;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                foreach (var o in _owned)
                {
                    o.Dispose();
                }
            }

            base.Dispose(disposing);
        }
    }
}
