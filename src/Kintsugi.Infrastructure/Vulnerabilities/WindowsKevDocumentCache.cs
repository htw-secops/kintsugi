using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Kintsugi.Application.Vulnerabilities;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Kintsugi.Infrastructure.Vulnerabilities;

/// <summary>The process and disk caches share the original download time.
/// A month fetched before rollover keeps its shorter lifetime after rollover.</summary>
internal sealed record WindowsKevDocument(DateTimeOffset ReceivedUtc, FrozenDictionary<string, WindowsKevAdvisory> Facts)
{
    public TimeSpan Remaining(DateOnly month, DateTimeOffset now)
    {
        if (ReceivedUtc > now) return TimeSpan.Zero;
        var receivedMonth = new DateOnly(ReceivedUtc.UtcDateTime.Year, ReceivedUtc.UtcDateTime.Month, 1);
        if (month > receivedMonth) return TimeSpan.Zero;
        var lifetime = month == receivedMonth ? TimeSpan.FromHours(1) : TimeSpan.FromDays(1);
        return lifetime - (now - ReceivedUtc);
    }
}

/// <summary>Retain only validated public CVRF facts across restarts. Never cache
/// device inventory, decisions or a feed generation. A miss uses the ordinary
/// bounded Microsoft request. Change the protection purpose when parsing changes.</summary>
public sealed class WindowsKevDocumentCache(IConfiguration configuration, IDataProtectionProvider protection,
    ILogger<WindowsKevDocumentCache> logger)
{
    private const int MaxBytes = 1024 * 1024;
    private const int MaxExpandedBytes = 16 * 1024 * 1024;
    private readonly string _directory = Path.Combine(configuration["AgentPackages:Directory"] ?? "/data/agent-packages",
        ".kev-msrc");
    private sealed record Entry(DateTimeOffset ReceivedUtc, WindowsKevAdvisory[] Advisories);

    internal void ReportRestored(int count) =>
        logger.LogInformation("Restored {Count} unexpired Microsoft advisory documents", count);

    // Reuse a slot only after it leaves the supported history. Bind the
    // authenticated payload to the actual month, not the reusable filename.
    private string FileFor(DateOnly month) => Path.Combine(_directory,
        ((month.Year * 12 + month.Month - 1) % WindowsKevClient.HistoryMonths).ToString("D3", CultureInfo.InvariantCulture) + ".bin");
    private IDataProtector Protector(DateOnly month) => protection.CreateProtector(
        // v2: inbox component tags changed which advisories need component evidence.
        // v3: Edge (Chromium-based) fixes are retained for Chromium CVEs.
        "Kintsugi.WindowsKevDocument.v3", month.ToString("yyyy-MM", CultureInfo.InvariantCulture));

    internal async Task<WindowsKevDocument?> ReadAsync(DateOnly month, CancellationToken token)
    {
        var file = FileFor(month);
        if (!File.Exists(file)) return null;
        try
        {
            await using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var size = input.Length;
            if (size is <= 0 or > MaxBytes) return null;
            var bytes = new byte[(int)size];
            await input.ReadExactlyAsync(bytes, token);
            var packed = Protector(month).Unprotect(bytes);
            if (packed.Length <= sizeof(int)) return null;
            var length = BinaryPrimitives.ReadInt32LittleEndian(packed);
            if (length is <= 0 or > MaxExpandedBytes) return null;
            var data = new byte[length];
            if (!BrotliDecoder.TryDecompress(packed.AsSpan(sizeof(int)), data, out var written) || written != length)
                return null;
            var payload = JsonSerializer.Deserialize<Entry>(data);
            if (payload?.Advisories is not { Length: > 0 } facts) return null;
            return new(payload.ReceivedUtc, facts.ToFrozenDictionary(row => row.Cve, StringComparer.Ordinal));
        }
        catch (Exception ex) when (CacheFailure(ex))
        {
            logger.LogWarning("Ignoring an unreadable Windows advisory cache entry ({ErrorType})", ex.GetType().Name);
            return null;
        }
    }

    // The client holds the download gate through renewal. Hide the old revision
    // from restarts before fetching a replacement. A crash or a failed write
    // then leaves at most a staging file, which ReadAsync never opens.
    internal bool TryBeginRenewal(DateOnly month, out bool staged)
    {
        staged = false;
        var file = FileFor(month);
        try
        {
            File.Move(file, file + ".tmp", overwrite: true);
            staged = true;
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // An in-memory month has no durable predecessor to invalidate.
            return true;
        }
        catch (Exception ex) when (CacheFailure(ex))
        {
            logger.LogWarning("Could not retire the prior Windows advisory document ({ErrorType})", ex.GetType().Name);
            return false;
        }
    }

    // Only a failed download can put the original bytes back. Never call
    // this once the replacement has validated, even if its write fails.
    internal void RestoreAfterFailedDownload(DateOnly month)
    {
        var file = FileFor(month);
        try { File.Move(file + ".tmp", file); }
        catch (Exception ex) when (CacheFailure(ex))
        {
            logger.LogWarning("Could not restore the prior Windows advisory document ({ErrorType})", ex.GetType().Name);
        }
    }

    internal async Task WriteAsync(DateOnly month, WindowsKevDocument document, CancellationToken token)
    {
        var file = FileFor(month);
        // Writes run under the download gate. Reuse the same staging slot
        // after an interrupted process so abandoned files cannot accumulate.
        var staging = file + ".tmp";
        try
        {
            var data = JsonSerializer.SerializeToUtf8Bytes(new Entry(document.ReceivedUtc, [.. document.Facts.Values]));
            if (data.Length > MaxExpandedBytes) return;
            // A large release can repeat the same Windows products thousands
            // of times. Authenticate the bounded length along with the facts.
            var packed = new byte[Math.Min(MaxBytes, sizeof(int) + BrotliEncoder.GetMaxCompressedLength(data.Length))];
            BinaryPrimitives.WriteInt32LittleEndian(packed, data.Length);
            if (!BrotliEncoder.TryCompress(data, packed.AsSpan(sizeof(int)), out var size, quality: 1, window: 22)) return;
            var bytes = Protector(month).Protect(packed[..(sizeof(int) + size)]);
            if (bytes.Length > MaxBytes) return;
            Directory.CreateDirectory(_directory);
            await using var output = new FileStream(staging, FileMode.Create, FileAccess.Write, FileShare.Delete);
            try
            {
                await output.WriteAsync(bytes, token);
                await output.FlushAsync(token);
                File.Move(staging, file, overwrite: true);
            }
            catch
            {
                File.Delete(staging);
                throw;
            }
        }
        catch (Exception ex) when (CacheFailure(ex))
        {
            logger.LogWarning("Could not retain Windows advisory data for restart ({ErrorType})", ex.GetType().Name);
        }
    }

    private static bool CacheFailure(Exception ex) => ex is IOException or UnauthorizedAccessException
        or CryptographicException or JsonException or ArgumentException or InvalidOperationException or NotSupportedException;
}
