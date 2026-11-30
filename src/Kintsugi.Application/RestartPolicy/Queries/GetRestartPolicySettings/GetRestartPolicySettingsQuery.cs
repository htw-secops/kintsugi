using MediatR;

namespace Kintsugi.Application.RestartPolicy.Queries.GetRestartPolicySettings;

public record GetRestartPolicySettingsQuery : IRequest<RestartPolicySettingsDto>;
