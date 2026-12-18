using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Autonomy.Queries.GetExposureReport;

public sealed class GetExposureReportQueryHandler(
    IVulnerabilityRepository vulnerabilities, IKevBacklogSnapshotRepository snapshots,
    IKevExposureRepository exposures, ICveTreatmentRepository treatmentRepository, TimeProvider time)
    : IRequestHandler<GetExposureReportQuery, ExposureReportDto>
{
    public async Task<ExposureReportDto> Handle(GetExposureReportQuery request, CancellationToken cancellationToken)
    {
        var reading = await exposures.ReadAsync(cancellationToken);
        var now = time.GetUtcNow();
        if (reading == null || !reading.IsCurrent(now))
            throw new ExternalServiceException("There is no current Kintsugi KEV assessment.");

        var cves = await vulnerabilities.GetVulnerabilitiesByCveIdAsync(
            reading.Findings.Select(f => f.Cve).Distinct(StringComparer.Ordinal).ToList(), cancellationToken);
        var today = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var history = (await snapshots.GetSinceAsync(today.AddDays(-ExposureReport.TrendDays), cancellationToken))
            .Where(s => s.Basis == KevBacklogSnapshot.NativeBasis && s.SnapshotDateUtc < today)
            .Select(s => (s.SnapshotDateUtc, s.DevicesOpen))
            .ToList();

        var treatments = (await treatmentRepository.GetAllReadOnlyAsync(cancellationToken)).ToDictionary(t => t.CveId, StringComparer.OrdinalIgnoreCase);
        return ExposureReport.Build(now, reading, cves, history, treatments);
    }
}
