using Kintsugi.Domain.Common;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// Where one pending Windows update stands in the agent's download ahead of the install, as the host
/// last reported it. One row per (host, update id).
/// </summary>
/// <remarks>
/// The agent reports the whole current list each time, so a row is replaced when the update's state
/// moves and deleted when the update is no longer pending (it was installed, or superseded). Nothing
/// here is history: the Autonomy timeline is <see cref="HostEvent"/>'s job.
/// </remarks>
public class HostUpdateDownload : BaseEntity
{
    public const int UpdateIdLength = 36;
    public const int MaxTitleLength = 512;
    public const int MaxDetailLength = 64;

    public Guid HostId { get; private set; }

    /// <summary>Windows Update's <c>UpdateID</c>: a GUID.</summary>
    public string UpdateId { get; private set; } = default!;

    public string Title { get; private set; } = default!;

    public UpdateDownloadState State { get; private set; }

    /// <summary>The error code (<c>0x80240022</c>) for <see cref="UpdateDownloadState.Failed"/>, the reason
    /// for <see cref="UpdateDownloadState.Blocked"/>, otherwise null.</summary>
    public string? Detail { get; private set; }

    public DateTimeOffset LastReportedUtc { get; private set; }

    /// <summary>When <see cref="State"/> or <see cref="Detail"/> last changed.</summary>
    public DateTimeOffset LastChangedUtc { get; private set; }

    private HostUpdateDownload()
    {
    }

    public static HostUpdateDownload Create(Guid hostId, string updateId, string title, UpdateDownloadState state, string? detail, DateTimeOffset at)
    {
        if (hostId == Guid.Empty || string.IsNullOrWhiteSpace(updateId))
        {
            throw new DomainException("An update download must name its host and update.");
        }

        return new HostUpdateDownload
        {
            HostId = hostId,
            UpdateId = updateId,
            Title = title,
            State = state,
            Detail = detail,
            LastReportedUtc = at,
            LastChangedUtc = at,
        };
    }

    /// <summary>Takes a new report of the same update. <see cref="LastChangedUtc"/> moves only when the state
    /// or its detail did, so "stuck in Downloading for a day" can be read off it.</summary>
    public void Report(string title, UpdateDownloadState state, string? detail, DateTimeOffset at)
    {
        if (state != State || detail != Detail)
        {
            LastChangedUtc = at;
        }

        Title = title;
        State = state;
        Detail = detail;
        LastReportedUtc = at;
        MarkUpdated();
    }
}
