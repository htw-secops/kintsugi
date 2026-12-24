using MediatR;

namespace Kintsugi.Application.Vulnerabilities.Commands.SetCveTreatment;

/// <summary>Sets who is accountable for an exploited CVE, when it should be fixed by and what protects devices until then.
/// Creates the record or replaces it. See <c>CveTreatment</c>.</summary>
/// <param name="UpdatedBy">Set by the controller from the admin session, never taken from the body.</param>
public record SetCveTreatmentCommand(string CveId, string Owner, DateOnly? TargetDate, string? InterimControl, string UpdatedBy = "") : IRequest<Unit>;
