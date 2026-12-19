using Kintsugi.Domain.Common;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// One line of a Windows host's own Windows Update history (what Settings shows under Update history), as the agent last read it.
/// </summary>
/// <remarks>
/// The agent sends the newest entries each time and the server replaces the host's rows with them, so this is a copy of
/// Windows' list, not a log Kintsugi keeps of its own: the Autonomy timeline (<see cref="HostEvent"/>) is what Kintsugi
/// itself did. <see cref="BaseEntity.CreatedAtUtc"/> is when the copy was taken.
/// </remarks>
public class HostUpdateHistoryEntry : BaseEntity
{
    public const int UpdateIdLength = 36;
    public const int MaxTitleLength = 512;
    public const int MaxErrorCodeLength = 18;

    public Guid HostId { get; private set; }

    public DateTimeOffset OccurredUtc { get; private set; }

    /// <summary>Windows Update's <c>UpdateID</c> (a GUID), when Windows recorded one.</summary>
    public string? UpdateId { get; private set; }

    public string Title { get; private set; } = default!;

    public UpdateHistoryOperation Operation { get; private set; }

    public UpdateHistoryResult Result { get; private set; }

    /// <summary>The error code (<c>0x80070070</c>) when the entry did not succeed and Windows gave one.</summary>
    public string? ErrorCode { get; private set; }

    /// <summary>The exact build on which a separate read of Windows Update confirmed
    /// this update is still installed after a reboot. Null is unknown, including on old agents.</summary>
    public string? InstalledOnBuild { get; private set; }

    private HostUpdateHistoryEntry()
    {
    }

    public static HostUpdateHistoryEntry Create(
        Guid hostId, DateTimeOffset occurredUtc, string? updateId, string title,
        UpdateHistoryOperation operation, UpdateHistoryResult result, string? errorCode, string? installedOnBuild = null)
    {
        if (hostId == Guid.Empty || string.IsNullOrWhiteSpace(title))
        {
            throw new DomainException("A history entry must name its host and the update.");
        }

        return new HostUpdateHistoryEntry
        {
            HostId = hostId,
            OccurredUtc = occurredUtc,
            UpdateId = updateId,
            Title = title,
            Operation = operation,
            Result = result,
            ErrorCode = errorCode,
            InstalledOnBuild = operation == UpdateHistoryOperation.Install && result == UpdateHistoryResult.Succeeded &&
                errorCode == null && Guid.TryParseExact(updateId, "D", out var id) && id != Guid.Empty &&
                installedOnBuild is { Length: <= 16 } && installedOnBuild.Split('.') is [var build, var revision] &&
                build.Length is >= 4 and <= 6 && revision.Length is >= 1 and <= 9 &&
                build.All(char.IsAsciiDigit) && revision.All(char.IsAsciiDigit) ? installedOnBuild : null,
        };
    }
}
