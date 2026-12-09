using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Autonomy;

/// <summary>The fields of a host event that the Autonomy page needs to tell who started a patch, read
/// without the rest of the row (no output). <paramref name="Actor"/> is only read on a Patch now request,
/// to tell Kintsugi's own from a person's.</summary>
public record PatchActivityRecord(Guid HostId, HostEventKind Kind, string Subject, DateTimeOffset OccurredUtc, string? Actor = null);
