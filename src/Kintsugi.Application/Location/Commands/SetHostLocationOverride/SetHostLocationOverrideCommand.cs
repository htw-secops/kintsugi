using MediatR;
using FluentValidation;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Location.Commands.SetHostLocationOverride;

/// <summary>Sets one host's location override. Null means "use the fleet setting", for each field on its own.</summary>
public record SetHostLocationOverrideCommand(Guid HostId, bool? Enabled, int? IntervalMinutes) : IRequest<HostLocationSummaryDto>;

public class SetHostLocationOverrideCommandValidator : AbstractValidator<SetHostLocationOverrideCommand>
{
    public SetHostLocationOverrideCommandValidator()
    {
        RuleFor(x => x.IntervalMinutes)
            .InclusiveBetween(LocationSettings.MinIntervalMinutes, LocationSettings.MaxIntervalMinutes)
            .When(x => x.IntervalMinutes is not null);
    }
}

public class SetHostLocationOverrideCommandHandler : IRequestHandler<SetHostLocationOverrideCommand, HostLocationSummaryDto>
{
    private readonly IHostRepository _hosts;
    private readonly ILocationSettingsRepository _settings;
    private readonly IHostLocationRepository _readings;
    private readonly IUnitOfWork _unitOfWork;

    public SetHostLocationOverrideCommandHandler(
        IHostRepository hosts, ILocationSettingsRepository settings, IHostLocationRepository readings, IUnitOfWork unitOfWork)
    {
        _hosts = hosts;
        _settings = settings;
        _readings = readings;
        _unitOfWork = unitOfWork;
    }

    public async Task<HostLocationSummaryDto> Handle(SetHostLocationOverrideCommand request, CancellationToken cancellationToken)
    {
        var host = await _hosts.GetByIdAsync(request.HostId, cancellationToken)
            ?? throw new NotFoundException($"No host with id '{request.HostId}'.");

        host.SetLocationOverride(request.Enabled, request.IntervalMinutes);
        await _unitOfWork.SaveChangesAsync(cancellationToken);

        return await HostLocationSummaryReader.ReadAsync(host, _settings, _readings, cancellationToken);
    }
}

/// <summary>Builds the host panel's location summary. Shared by the read and the override write so both answer the same shape.</summary>
internal static class HostLocationSummaryReader
{
    public static async Task<HostLocationSummaryDto> ReadAsync(
        Host host, ILocationSettingsRepository settingsRepository, IHostLocationRepository readings, CancellationToken cancellationToken)
    {
        var settings = await settingsRepository.GetAsync(cancellationToken) ?? LocationSettings.Defaults();
        var last = await readings.GetLatestForHostAsync(host.Id, DateTimeOffset.UtcNow.AddDays(-settings.RetentionDays), cancellationToken);
        return new HostLocationSummaryDto(
            host.LocationEnabledOverride,
            host.LocationIntervalMinutesOverride,
            LocationPolicyResolver.For(host, settings),
            host.LocationStatus is { } s ? Kintsugi.Domain.Enums.HostLocationWire.ToWire(s) : null,
            host.LocationStatusDetail,
            host.LocationStatusUtc,
            last is null ? null : HostLocationDto.From(last));
    }
}
