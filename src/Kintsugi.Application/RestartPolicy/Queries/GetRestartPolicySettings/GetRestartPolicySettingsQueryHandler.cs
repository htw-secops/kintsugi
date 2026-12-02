using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.RestartPolicy.Queries.GetRestartPolicySettings;

public class GetRestartPolicySettingsQueryHandler : IRequestHandler<GetRestartPolicySettingsQuery, RestartPolicySettingsDto>
{
    private readonly IRestartPolicyRepository _repository;
    private readonly IHostRepository _hosts;

    public GetRestartPolicySettingsQueryHandler(IRestartPolicyRepository repository, IHostRepository hosts)
    {
        _repository = repository;
        _hosts = hosts;
    }

    public async Task<RestartPolicySettingsDto> Handle(GetRestartPolicySettingsQuery request, CancellationToken cancellationToken) =>
        await RestartPolicySettingsReader.ReadAsync(_repository, _hosts, cancellationToken);
}

/// <summary>Reads the saved policy (or the defaults), its rules, and the departments the hosts are filed under.</summary>
internal static class RestartPolicySettingsReader
{
    public static async Task<RestartPolicySettingsDto> ReadAsync(IRestartPolicyRepository repository, IHostRepository hosts, CancellationToken cancellationToken)
    {
        var settings = await repository.GetSettingsAsync(cancellationToken) ?? RestartPolicySettings.Defaults();
        var rules = await repository.GetRulesAsync(cancellationToken);
        var departments = (await hosts.GetAllAsync(cancellationToken))
            .Select(h => h.Department?.Trim())
            .Where(d => !string.IsNullOrEmpty(d))
            .Select(d => d!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase);
        return RestartPolicySettingsDto.From(settings, rules, departments);
    }
}
