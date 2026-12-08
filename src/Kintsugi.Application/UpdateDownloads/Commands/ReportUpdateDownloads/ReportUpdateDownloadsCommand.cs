using MediatR;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.UpdateDownloads.Commands.ReportUpdateDownloads;

/// <param name="UpdateId">Windows Update's <c>UpdateID</c>, a GUID.</param>
/// <param name="Title">The update's title, which carries its KB number.</param>
/// <param name="State"><c>NOT_STARTED</c>, <c>DOWNLOADING</c>, <c>READY</c>, <c>FAILED</c> or <c>BLOCKED</c>.</param>
/// <param name="Detail">The error code for FAILED (<c>0x80240022</c>), the reason for BLOCKED
/// (<c>metered</c>, <c>low_disk</c>, <c>low_battery</c>), otherwise null.</param>
public record UpdateDownloadInput(string UpdateId, string Title, string State, string? Detail);

/// <summary>
/// The Windows agent's report of every pending update it is downloading ahead of the install: the whole
/// current list, so an update missing from it is no longer pending. Sent with the agent's client
/// certificate (<c>POST /api/update-downloads</c>), never by a browser. An agent from before this existed
/// never sends it, and a host that has not reported simply has no rows.
/// </summary>
/// <param name="SystemDriveFreeBytes">Free space on the system drive when the report was sent, from Windows agent 0.81.0;
/// null from an older one. Read only to retry a Windows update that failed for disk space once space is freed.</param>
public record ReportUpdateDownloadsCommand(string SerialNumber, IReadOnlyList<UpdateDownloadInput> Updates, long? SystemDriveFreeBytes = null)
    : IRequest<int>, IAgentScopedRequest;
