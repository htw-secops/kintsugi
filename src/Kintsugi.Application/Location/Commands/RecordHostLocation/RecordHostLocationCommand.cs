using MediatR;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.Location.Commands.RecordHostLocation;

/// <summary>
/// A batch of location readings, sent by an agent with its client certificate (<c>POST /api/host-location</c>), never by a
/// browser. An empty batch is a status-only report (location blocked, say).
/// </summary>
/// <remarks>
/// <c>Source</c>, <c>Trigger</c> and <c>Status</c> are strings, not enums, on purpose: a word a newer agent adds must not fail an
/// older server's whole request. The handler reads them case-insensitively and maps a word it does not know to
/// <c>unknown</c> / <c>timer</c> / <c>error</c>. The spelling an agent writes is in <c>LocationEnums.cs</c>.
/// </remarks>
public record RecordHostLocationCommand(
    string SerialNumber,
    IReadOnlyList<LocationReadingRequest>? Readings,
    string? Status,
    string? StatusDetail) : IRequest<RecordHostLocationResult>, IAgentScopedRequest;

public record LocationReadingRequest(
    DateTimeOffset CapturedUtc, double Latitude, double Longitude, double AccuracyMetres, string? Source, string? Trigger);

/// <summary><c>Accepted</c> and <c>Skipped</c> count readings; <c>Location</c> is the host's effective setting, so a change
/// reaches a collecting agent within one interval.</summary>
public record RecordHostLocationResult(int Accepted, int Skipped, HostLocationPolicyDto Location);
