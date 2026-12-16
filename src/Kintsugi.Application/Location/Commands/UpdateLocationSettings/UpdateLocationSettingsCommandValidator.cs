using FluentValidation;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Location.Commands.UpdateLocationSettings;

public class UpdateLocationSettingsCommandValidator : AbstractValidator<UpdateLocationSettingsCommand>
{
    public UpdateLocationSettingsCommandValidator()
    {
        RuleFor(x => x.IntervalMinutes).InclusiveBetween(LocationSettings.MinIntervalMinutes, LocationSettings.MaxIntervalMinutes);
        RuleFor(x => x.RetentionDays).InclusiveBetween(LocationSettings.MinRetentionDays, LocationSettings.MaxRetentionDays);
    }
}
