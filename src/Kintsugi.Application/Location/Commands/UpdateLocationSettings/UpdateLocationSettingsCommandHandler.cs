using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Location.Commands.UpdateLocationSettings;

public class UpdateLocationSettingsCommandHandler : IRequestHandler<UpdateLocationSettingsCommand, LocationSettingsDto>
{
    private readonly ILocationSettingsRepository _repository;
    private readonly IUnitOfWork _unitOfWork;

    public UpdateLocationSettingsCommandHandler(ILocationSettingsRepository repository, IUnitOfWork unitOfWork)
    {
        _repository = repository;
        _unitOfWork = unitOfWork;
    }

    public async Task<LocationSettingsDto> Handle(UpdateLocationSettingsCommand request, CancellationToken cancellationToken)
    {
        var settings = await _repository.GetAsync(cancellationToken);
        if (settings is null)
        {
            settings = LocationSettings.Create(request.Enabled, request.IntervalMinutes, request.RetentionDays);
            await _repository.AddAsync(settings, cancellationToken);
        }
        else
        {
            settings.Update(request.Enabled, request.IntervalMinutes, request.RetentionDays);
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return LocationSettingsDto.From(settings);
    }
}
