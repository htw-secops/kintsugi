using MediatR;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.SecurityAgents.Queries.GetSecurityAgentProviders;

/// <summary>The config-defined providers every agent should check, for <c>GET /api/security-agent-providers</c>.
/// The same for every host, like the patching policy, so it carries no serial number.</summary>
public record GetSecurityAgentProvidersQuery : IRequest<SecurityAgentProvidersDto>;

public record SecurityAgentProvidersDto(IReadOnlyList<SecurityProviderDefinition> Providers);

public class GetSecurityAgentProvidersQueryHandler : IRequestHandler<GetSecurityAgentProvidersQuery, SecurityAgentProvidersDto>
{
    private readonly ISecurityAgentExpectations _expectations;

    public GetSecurityAgentProvidersQueryHandler(ISecurityAgentExpectations expectations)
    {
        _expectations = expectations;
    }

    public Task<SecurityAgentProvidersDto> Handle(GetSecurityAgentProvidersQuery request, CancellationToken cancellationToken) =>
        Task.FromResult(new SecurityAgentProvidersDto(_expectations.Definitions()));
}
