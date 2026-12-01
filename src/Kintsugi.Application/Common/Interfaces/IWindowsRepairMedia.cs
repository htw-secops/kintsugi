namespace Kintsugi.Application.Common.Interfaces;

/// <summary>
/// Kintsugi's copy of Microsoft's Windows 11 installation ISO, one per language, which the Windows agent uses for an
/// in-place repair install when Windows Update can no longer repair itself (<c>repair_install.rs</c>). An
/// administrator asks for each one from the Clients screen with Microsoft's download link and the SHA-256 Microsoft
/// publishes beside it; that request is the human approval, so the server signs what it was told then
/// (<see cref="Kintsugi.Application.WindowsRepairMedia.WindowsRepairMediaRules.CanonicalText"/>) and downloads the bytes afterwards, offering
/// them only when they hash to it.
/// </summary>
public interface IWindowsRepairMedia
{
    /// <summary>The media on offer and the download in progress or last failed, for the Clients screen.</summary>
    Task<WindowsRepairMediaStatus> GetStatusAsync(CancellationToken cancellationToken);

    /// <summary>One medium's ISO, or null for a name nothing on offer has.</summary>
    Task<Stream?> OpenFileAsync(string fileName, CancellationToken cancellationToken);

    /// <summary>
    /// Queues a download. Throws <see cref="ArgumentException"/> for a link, hash, build or language the rules refuse,
    /// and <see cref="InvalidOperationException"/> while another download is queued or running.
    /// </summary>
    Task<WindowsRepairMediaJob> RequestAsync(
        string downloadUrl, string sha256, int build, string language, string requestedBy, CancellationToken cancellationToken);

    /// <summary>Downloads the queued request, if any. Run by the background service; a failure is recorded on the job.</summary>
    Task ProcessQueuedAsync(CancellationToken cancellationToken);
}

/// <param name="Signature">This server's signature over <c>WindowsRepairMediaRules.CanonicalText</c> of the hash, build
/// and language, which the agent verifies against the key it pinned at enrolment before it downloads anything.</param>
public sealed record WindowsRepairMedium(
    string FileName, string Sha256, long SizeBytes, int Build, string Language, string Signature,
    DateTimeOffset MirroredUtc, string RequestedBy);

/// <param name="State">"Queued", "Downloading" or "Failed". A download that succeeds becomes a medium and leaves no job.</param>
public sealed record WindowsRepairMediaJob(
    string DownloadUrl, string Sha256, int Build, string Language, string Signature, string RequestedBy,
    DateTimeOffset RequestedUtc, string State, string? Error);

public sealed record WindowsRepairMediaStatus(IReadOnlyList<WindowsRepairMedium> Media, WindowsRepairMediaJob? Job);
