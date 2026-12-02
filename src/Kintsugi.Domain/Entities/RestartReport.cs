using Kintsugi.Domain.Common;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// One finished restart cycle on one host, as its agent saw it: when the restart became necessary, when it was due, how it
/// ended, and which of the person's options were used. History only; nothing reads it to decide anything.
/// </summary>
/// <remarks>
/// A cycle is identified by the host and the moment it became necessary, so an agent that sends the same report again
/// (a retry after a lost answer) adds nothing.
/// </remarks>
public class RestartReport : BaseEntity
{
    public const int MaxSnoozes = 100;

    public Guid HostId { get; private set; }

    public DateTimeOffset RequiredAtUtc { get; private set; }

    public DateTimeOffset DeadlineAtUtc { get; private set; }

    public RestartMethod Method { get; private set; }

    public int SnoozesUsed { get; private set; }

    public bool ExtensionUsed { get; private set; }

    public bool CallGraceUsed { get; private set; }

    private RestartReport()
    {
    }

    public static RestartReport Record(
        Guid hostId,
        DateTimeOffset requiredAtUtc,
        DateTimeOffset deadlineAtUtc,
        RestartMethod method,
        int snoozesUsed,
        bool extensionUsed,
        bool callGraceUsed)
    {
        if (!Enum.IsDefined(method))
        {
            throw new DomainException("Unknown restart method.");
        }

        if (deadlineAtUtc < requiredAtUtc)
        {
            throw new DomainException("A restart cannot be due before it became necessary.");
        }

        if (snoozesUsed is < 0 or > MaxSnoozes)
        {
            throw new DomainException($"The number of snoozes is between 0 and {MaxSnoozes}.");
        }

        return new RestartReport
        {
            HostId = hostId,
            RequiredAtUtc = requiredAtUtc,
            DeadlineAtUtc = deadlineAtUtc,
            Method = method,
            SnoozesUsed = snoozesUsed,
            ExtensionUsed = extensionUsed,
            CallGraceUsed = callGraceUsed,
        };
    }
}
