using MediatR;

namespace Kintsugi.Application.Autonomy.Queries.GetExposureReport;

/// <summary>The outstanding known-exploited vulnerabilities, with their ages and an estimate of when they reach zero.</summary>
public record GetExposureReportQuery : IRequest<ExposureReportDto>;
