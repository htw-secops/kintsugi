using MediatR;

namespace Kintsugi.Application.Location.Commands.UpdateLocationSettings;

public record UpdateLocationSettingsCommand(bool Enabled, int IntervalMinutes, int RetentionDays) : IRequest<LocationSettingsDto>;
