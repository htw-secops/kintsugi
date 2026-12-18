using MediatR;

namespace Kintsugi.Application.Autonomy.Queries.GetEndOfLifeReport;

/// <summary>Which devices run an operating system its vendor no longer fixes, or soon will stop fixing. See <c>EndOfLifeReport</c>.</summary>
public record GetEndOfLifeReportQuery : IRequest<EndOfLifeReportDto>;
