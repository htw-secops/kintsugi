using MediatR;
using FluentValidation;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Hosts;
using Kintsugi.Application.Location.Commands.SetHostLocationOverride;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Location.Queries;

public record GetLocationSettingsQuery : IRequest<LocationSettingsDto>;

public class GetLocationSettingsQueryHandler : IRequestHandler<GetLocationSettingsQuery, LocationSettingsDto>
{
    private readonly ILocationSettingsRepository _repository;

    public GetLocationSettingsQueryHandler(ILocationSettingsRepository repository) => _repository = repository;

    public async Task<LocationSettingsDto> Handle(GetLocationSettingsQuery request, CancellationToken cancellationToken) =>
        LocationSettingsDto.From(await _repository.GetAsync(cancellationToken) ?? LocationSettings.Defaults());
}

/// <summary>The newest reading per host inside the retention: the Locations map.</summary>
public record GetLatestLocationsQuery : IRequest<IReadOnlyList<LatestHostLocationDto>>;

public class GetLatestLocationsQueryHandler : IRequestHandler<GetLatestLocationsQuery, IReadOnlyList<LatestHostLocationDto>>
{
    private readonly IHostRepository _hosts;
    private readonly ILocationSettingsRepository _settings;
    private readonly IHostLocationRepository _readings;

    public GetLatestLocationsQueryHandler(IHostRepository hosts, ILocationSettingsRepository settings, IHostLocationRepository readings)
    {
        _hosts = hosts;
        _settings = settings;
        _readings = readings;
    }

    public async Task<IReadOnlyList<LatestHostLocationDto>> Handle(GetLatestLocationsQuery request, CancellationToken cancellationToken)
    {
        var settings = await _settings.GetAsync(cancellationToken) ?? LocationSettings.Defaults();
        var latest = await _readings.GetLatestPerHostAsync(DateTimeOffset.UtcNow.AddDays(-settings.RetentionDays), cancellationToken);
        var hosts = (await _hosts.GetAllAsync(cancellationToken)).ToDictionary(h => h.Id);

        return latest
            .Where(r => hosts.ContainsKey(r.HostId)) // a host pending removal is not shown
            .Select(r =>
            {
                var host = hosts[r.HostId];
                return new LatestHostLocationDto(
                    host.Id,
                    host.Hostname,
                    Person(host),
                    r.CapturedUtc,
                    r.ReceivedUtc,
                    r.Latitude,
                    r.Longitude,
                    r.AccuracyMetres,
                    HostLocationWire.ToWire(r.Source),
                    HostLocationWire.ToWire(r.Trigger),
                    host.LocationStatus is { } s ? HostLocationWire.ToWire(s) : null,
                    host.LocationStatusDetail,
                    host.LocationStatusUtc);
            })
            .OrderBy(d => d.HostName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>The short assigned name (never the full one: reading that takes a recorded reveal), else the last signed-in
    /// user, else null so the UI shows the host name.</summary>
    internal static string? Person(Host host)
    {
        var assigned = AssignedPerson.ShortName(host.AssignedName);
        if (assigned is not null)
        {
            return assigned;
        }

        return string.IsNullOrWhiteSpace(host.LastLoggedInUser) ? null : host.LastLoggedInUser;
    }
}

/// <summary>One host's readings in a span, oldest first. The span is capped so one request cannot read the whole table.</summary>
public record GetHostLocationsQuery(Guid HostId, DateTimeOffset FromUtc, DateTimeOffset ToUtc) : IRequest<IReadOnlyList<HostLocationDto>>
{
    public const int MaxSpanDays = 31;
}

public class GetHostLocationsQueryValidator : AbstractValidator<GetHostLocationsQuery>
{
    public GetHostLocationsQueryValidator()
    {
        RuleFor(x => x.ToUtc).GreaterThan(x => x.FromUtc).WithMessage("toUtc must be after fromUtc.");
        RuleFor(x => x)
            .Must(x => x.ToUtc - x.FromUtc <= TimeSpan.FromDays(GetHostLocationsQuery.MaxSpanDays))
            .WithMessage($"The span may be at most {GetHostLocationsQuery.MaxSpanDays} days.");
    }
}

public class GetHostLocationsQueryHandler : IRequestHandler<GetHostLocationsQuery, IReadOnlyList<HostLocationDto>>
{
    private readonly IHostRepository _hosts;
    private readonly IHostLocationRepository _readings;

    public GetHostLocationsQueryHandler(IHostRepository hosts, IHostLocationRepository readings)
    {
        _hosts = hosts;
        _readings = readings;
    }

    public async Task<IReadOnlyList<HostLocationDto>> Handle(GetHostLocationsQuery request, CancellationToken cancellationToken)
    {
        _ = await _hosts.GetByIdAsync(request.HostId, cancellationToken)
            ?? throw new NotFoundException($"No host with id '{request.HostId}'.");
        return (await _readings.GetForHostAsync(request.HostId, request.FromUtc, request.ToUtc, cancellationToken))
            .Select(HostLocationDto.From)
            .ToList();
    }
}

public record GetHostLocationSummaryQuery(Guid HostId) : IRequest<HostLocationSummaryDto>;

public class GetHostLocationSummaryQueryHandler : IRequestHandler<GetHostLocationSummaryQuery, HostLocationSummaryDto>
{
    private readonly IHostRepository _hosts;
    private readonly ILocationSettingsRepository _settings;
    private readonly IHostLocationRepository _readings;

    public GetHostLocationSummaryQueryHandler(IHostRepository hosts, ILocationSettingsRepository settings, IHostLocationRepository readings)
    {
        _hosts = hosts;
        _settings = settings;
        _readings = readings;
    }

    public async Task<HostLocationSummaryDto> Handle(GetHostLocationSummaryQuery request, CancellationToken cancellationToken)
    {
        var host = await _hosts.GetByIdAsync(request.HostId, cancellationToken)
            ?? throw new NotFoundException($"No host with id '{request.HostId}'.");
        return await HostLocationSummaryReader.ReadAsync(host, _settings, _readings, cancellationToken);
    }
}
