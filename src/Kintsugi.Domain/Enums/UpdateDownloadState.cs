namespace Kintsugi.Domain.Enums;

/// <summary>
/// Where one pending Windows update stands in the agent's download ahead of the install.
/// </summary>
/// <remarks>
/// Stored by name, so a value can be added but never renamed. The Windows agent sends these as the
/// upper-case words <c>NOT_STARTED</c>, <c>DOWNLOADING</c>, <c>READY</c>, <c>FAILED</c> and <c>BLOCKED</c>
/// (see <c>ReportUpdateDownloadsCommandValidator.WireNames</c>).
/// </remarks>
public enum UpdateDownloadState
{
    NotStarted,
    Downloading,

    /// <summary>The files are on the host: an install will not have to download.</summary>
    Ready,

    /// <summary>The download failed; the detail is the Windows error code.</summary>
    Failed,

    /// <summary>Not tried: the detail says why (<c>metered</c>, <c>low_disk</c>, <c>low_battery</c>).</summary>
    Blocked,
}
