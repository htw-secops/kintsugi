using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.WindowsRepairMedia;
using Kintsugi.Infrastructure.Storage;

namespace Kintsugi.Infrastructure.WindowsRepairMedia;

/// <summary>
/// Keeps Kintsugi's copies of the Windows 11 ISO under <c>&lt;AgentPackages:Directory&gt;/windows-media/</c>: the ISOs,
/// <c>media.json</c> saying what is on offer, and <c>job.json</c> for the one download queued, running or last failed.
/// See <see cref="IWindowsRepairMedia"/> for why it exists. Files on the data volume rather than rows, like
/// <c>AppInstallerMirror</c>: the ISO has to be there anyway, and the two cannot then disagree.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The administrator's request is the approval, and it is signed then.</strong> Microsoft publishes each ISO's
/// SHA-256 beside its link; the request carries it, the server signs it with the build and language at once, and the
/// downloaded bytes are offered only if they hash to it. A medium nobody asked for, or one whose bytes changed, has no
/// signature the agent will accept.
/// </para>
/// <para>
/// <strong>One medium per language.</strong> A new one for a language replaces the old once it has downloaded and
/// checked out, so a failed download never leaves a language with nothing. An ISO is about 7 GB, so the volume has to
/// hold one per language the fleet runs, plus the one downloading.
/// </para>
/// </remarks>
public class WindowsRepairMediaMirror : IWindowsRepairMedia
{
    private const string MediaFileName = "media.json";
    private const string JobFileName = "job.json";
    private const string Queued = "Queued";
    private const string Downloading = "Downloading";
    private const string Failed = "Failed";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Guards the two JSON files, never a download. The background service is the only downloader, and a download
    // holding this would make a request wait hours.
    private static readonly SemaphoreSlim FileLock = new(1, 1);

    // Whether this process is downloading. A job.json saying "Downloading" with this false was left by a process that
    // stopped part-way, and is taken up again.
    private static int _running;

    private readonly HttpClient _httpClient;
    private readonly IArtifactSigningService _signing;
    private readonly string _root;

    /// <summary>How long one download may take. The client has no timeout of its own: <see cref="HttpClient.Timeout"/>
    /// would end a 7 GB download on a slow day, and stops at the headers when the body is streamed in any case.</summary>
    public TimeSpan DownloadDeadline { get; init; } = TimeSpan.FromHours(3);

    /// <summary>Kept free on the volume beyond the ISO itself, so a full volume does not also stop agent packages being published.</summary>
    public long FreeSpaceMargin { get; init; } = 1L << 30;

    /// <summary>Free bytes where the media are kept, or null when it cannot be read (the check is then skipped). Replaced by tests.</summary>
    public Func<string, long?> FreeSpace { get; init; } = DefaultFreeSpace;

    public WindowsRepairMediaMirror(HttpClient httpClient, IArtifactSigningService signing, IConfiguration configuration)
    {
        _httpClient = httpClient;
        _signing = signing;
        _root = Path.Combine(configuration["AgentPackages:Directory"] ?? "/data/agent-packages", "windows-media");
    }

    public async Task<WindowsRepairMediaStatus> GetStatusAsync(CancellationToken cancellationToken) =>
        new(await ReadAsync<List<WindowsRepairMedium>>(MediaFileName, cancellationToken) ?? [],
            await ReadAsync<WindowsRepairMediaJob>(JobFileName, cancellationToken));

    public async Task<Stream?> OpenFileAsync(string fileName, CancellationToken cancellationToken)
    {
        var media = await ReadAsync<List<WindowsRepairMedium>>(MediaFileName, cancellationToken) ?? [];
        if (!media.Any(m => string.Equals(m.FileName, fileName, StringComparison.Ordinal)))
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

    public async Task<WindowsRepairMediaJob> RequestAsync(
        string downloadUrl, string sha256, int build, string language, string requestedBy, CancellationToken cancellationToken)
    {
        var (url, hash, checkedBuild, tag) = WindowsRepairMediaRules.Normalise(downloadUrl, sha256, build, language);
        var signature = _signing.Sign(WindowsRepairMediaRules.CanonicalText(hash, checkedBuild, tag))
            ?? throw new InvalidOperationException("This server could not sign the request.");

        await FileLock.WaitAsync(cancellationToken);
        try
        {
            if (await ReadAsync<WindowsRepairMediaJob>(JobFileName, cancellationToken) is { State: Queued or Downloading } busy)
            {
                throw new InvalidOperationException(
                    $"Build {busy.Build} ({busy.Language}) is already {busy.State.ToLowerInvariant()}; wait for it to finish or fail.");
            }

            var job = new WindowsRepairMediaJob(url.AbsoluteUri, hash, checkedBuild, tag, signature, requestedBy, DateTimeOffset.UtcNow, Queued, null);
            await WriteAsync(JobFileName, job, cancellationToken);
            return job;
        }
        finally
        {
            FileLock.Release();
        }
    }

    public async Task ProcessQueuedAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            return;
        }

        try
        {
            WindowsRepairMediaJob? job;
            await FileLock.WaitAsync(cancellationToken);
            try
            {
                job = await ReadAsync<WindowsRepairMediaJob>(JobFileName, cancellationToken);
                if (job is not { State: Queued or Downloading })
                {
                    return;
                }

                job = job with { State = Downloading, Error = null };
                await WriteAsync(JobFileName, job, cancellationToken);
            }
            finally
            {
                FileLock.Release();
            }

            var fileName = WindowsRepairMediaRules.FileName(job.Sha256, job.Build, job.Language);
            var partial = Path.Combine(_root, fileName + ".partial");
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(DownloadDeadline);
                long size;
                try
                {
                    size = await DownloadAsync(new Uri(job.DownloadUrl), job.Sha256, partial, deadline.Token);
                }
                catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException($"Downloading the ISO took longer than {DownloadDeadline.TotalHours:0} hours.", ex);
                }

                File.Move(partial, Path.Combine(_root, fileName), overwrite: true);
                await PublishAsync(new WindowsRepairMedium(
                    fileName, job.Sha256, size, job.Build, job.Language, job.Signature, DateTimeOffset.UtcNow, job.RequestedBy), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // Not left behind: a partial ISO is gigabytes on a shared volume.
                File.Delete(partial);
                await FileLock.WaitAsync(CancellationToken.None);
                try
                {
                    await WriteAsync(JobFileName, job with { State = Failed, Error = ex.Message }, CancellationToken.None);
                }
                finally
                {
                    FileLock.Release();
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _running, 0);
        }
    }

    /// <summary>Adds the medium, retires the one it replaces, clears the job, and deletes any ISO nothing offers.</summary>
    private async Task PublishAsync(WindowsRepairMedium medium, CancellationToken cancellationToken)
    {
        await FileLock.WaitAsync(cancellationToken);
        try
        {
            var media = (await ReadAsync<List<WindowsRepairMedium>>(MediaFileName, cancellationToken) ?? [])
                .Where(m => !string.Equals(m.Language, medium.Language, StringComparison.Ordinal))
                .Append(medium)
                .OrderBy(m => m.Language, StringComparer.Ordinal)
                .ToList();
            await WriteAsync(MediaFileName, media, cancellationToken);
            File.Delete(Path.Combine(_root, JobFileName));

            var offered = media.Select(m => m.FileName).ToHashSet(StringComparer.Ordinal);
            foreach (var file in Directory.GetFiles(_root, "*.iso"))
            {
                if (!offered.Contains(Path.GetFileName(file)))
                {
                    File.Delete(file);
                }
            }
        }
        finally
        {
            FileLock.Release();
        }
    }

    /// <summary>Streams the ISO to <paramref name="destination"/>, hashing as it goes, and returns its size. Redirects
    /// are followed by hand and only to Microsoft's ISO hosts (the client follows none itself).</summary>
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
                if (hop >= 3 || !WindowsRepairMediaRules.IsAllowed(next))
                {
                    throw new InvalidOperationException($"Microsoft's link redirected to {next.Host}, which is not one of Microsoft's Windows download hosts.");
                }

                current = next;
                continue;
            }

            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone)
            {
                throw new InvalidOperationException(
                    $"Microsoft refused the link (HTTP {(int)response.StatusCode}). Its links stop working 24 hours after they are made: copy a fresh one.");
            }

            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } length && FreeSpace(_root) is { } free && free < length + FreeSpaceMargin)
            {
                throw new InvalidOperationException(
                    $"The ISO is {Gigabytes(length)} and the server's data volume has {Gigabytes(free)} free; it needs {Gigabytes(length + FreeSpaceMargin)}.");
            }

            using var sha256 = SHA256.Create();
            long size;
            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var file = File.Create(destination))
            {
                await using (var hashing = new CryptoStream(file, sha256, CryptoStreamMode.Write, leaveOpen: true))
                {
                    await source.CopyToAsync(hashing, cancellationToken);
                }

                size = file.Length;
            }

            var actual = Convert.ToHexString(sha256.Hash!).ToLowerInvariant();
            if (actual != expectedSha256)
            {
                throw new InvalidOperationException(
                    $"The downloaded ISO does not match the SHA-256 given for it ({actual}, expected {expectedSha256}). Check the hash against the language you downloaded.");
            }

            return size;
        }
    }

    private async Task<T?> ReadAsync<T>(string name, CancellationToken cancellationToken) where T : class
    {
        var path = Path.Combine(_root, name);
        if (!File.Exists(path))
        {
            return null;
        }

        // A damaged file reads as nothing, as AppInstallerMirror's offer does: the next request or download writes a new one.
        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<T>(stream, Json, cancellationToken);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task WriteAsync<T>(string name, T value, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_root);
        var temporary = Path.Combine(_root, name + ".tmp");
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(value, Json), cancellationToken);
        File.Move(temporary, Path.Combine(_root, name), overwrite: true);
    }

    private static string Gigabytes(long bytes) => $"{bytes / (double)(1L << 30):0.0} GB";

    private static long? DefaultFreeSpace(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            return new DriveInfo(path).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
