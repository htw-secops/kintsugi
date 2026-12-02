using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.RestartPolicy.Commands.ReportRestart;

/// <summary>
/// A finished restart cycle, sent by a Windows agent with its client certificate (<c>POST /api/restart-reports</c>), never by
/// a browser. Returns true when it was recorded, false when the same cycle had already been reported.
/// </summary>
public record ReportRestartCommand(
    string SerialNumber,
    DateTimeOffset RequiredAtUtc,
    DateTimeOffset DeadlineAtUtc,
    RestartMethod Method,
    int SnoozesUsed,
    bool ExtensionUsed,
    bool CallGraceUsed) : IRequest<bool>, IAgentScopedRequest;
