using MediatR;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.UpdateHistory.Commands.ReportUpdateHistory;

/// <param name="OccurredUtc">When Windows recorded the entry.</param>
/// <param name="UpdateId">Windows Update's <c>UpdateID</c>, a GUID, when Windows recorded one.</param>
/// <param name="Title">The update's title, which carries its KB number.</param>
/// <param name="Operation"><c>INSTALL</c> or <c>UNINSTALL</c>.</param>
/// <param name="Result"><c>IN_PROGRESS</c>, <c>SUCCEEDED</c>, <c>SUCCEEDED_WITH_ERRORS</c>, <c>FAILED</c> or <c>ABORTED</c>.</param>
/// <param name="ErrorCode">An error code like <c>0x80070070</c>, only for a result that is not a plain success.</param>
/// <param name="InstalledOnBuild">Optional independent post-boot Windows Update confirmation on this build.</param>
public record UpdateHistoryInput(DateTimeOffset OccurredUtc, string? UpdateId, string Title, string Operation,
    string Result, string? ErrorCode, string? InstalledOnBuild = null);

/// <summary>
/// The Windows agent's copy of the newest entries of the host's own Windows Update history. The whole list each time:
/// the host's stored rows are replaced by it. Sent with the agent's client certificate (<c>POST /api/update-history</c>),
/// never by a browser. A host whose agent does not send it simply has no rows.
/// </summary>
public record ReportUpdateHistoryCommand(string SerialNumber, IReadOnlyList<UpdateHistoryInput> Entries)
    : IRequest<int>, IAgentScopedRequest;
