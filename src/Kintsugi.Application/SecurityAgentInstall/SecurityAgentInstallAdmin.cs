using FluentValidation;
using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.SecurityAgentInstall;

/// <summary>What the policy page shows. Never carries the provisioning token, only whether one is stored.</summary>
public record SecurityAgentInstallPolicyDto(
    string Provider, bool InstallsEnabled, int MaxInstallsPerHour, string? PinnedVersionWindows, string? PinnedVersionMacOs,
    string? PinnedVersionLinux, bool HasProvisioningToken, string ExcludeTerms);

public record GetSecurityAgentInstallPolicyQuery : IRequest<SecurityAgentInstallPolicyDto>;

/// <summary>Saves the install policy. A blank <see cref="ProvisioningToken"/> keeps the stored one.
/// <see cref="InstallsEnabled"/> false is the kill switch.</summary>
public record UpdateSecurityAgentInstallPolicyCommand(
    string Provider, bool InstallsEnabled, int? MaxInstallsPerHour, string? PinnedVersionWindows, string? PinnedVersionMacOs,
    string? PinnedVersionLinux, string? ProvisioningToken, bool ClearProvisioningToken, string? ExcludeTerms)
    : IRequest<SecurityAgentInstallPolicyDto>;

public record SecurityAgentInstallJobDto(
    Guid Id, string Provider, string Version, string Status, string? Reason, string? Error, int Attempts, bool FlaggedForIt,
    DateTimeOffset CreatedAtUtc, DateTimeOffset? LastStartedUtc, DateTimeOffset? InstalledUtc, DateTimeOffset? VerifiedUtc, bool RestartRequired);

public record GetHostSecurityAgentInstallsQuery(Guid HostId) : IRequest<IReadOnlyList<SecurityAgentInstallJobDto>>;

/// <summary>A person has looked at a flagged job: it stops blocking, so the host's next report can queue a new one.</summary>
public record ClearSecurityAgentInstallFlagCommand(Guid JobId) : IRequest;

public class UpdateSecurityAgentInstallPolicyCommandValidator : AbstractValidator<UpdateSecurityAgentInstallPolicyCommand>
{
    public UpdateSecurityAgentInstallPolicyCommandValidator()
    {
        RuleFor(x => x.Provider).NotEmpty().MaximumLength(HostSecurityAgent.MaxProviderLength);
    }
}

public class SecurityAgentInstallAdminHandlers :
    IRequestHandler<GetSecurityAgentInstallPolicyQuery, SecurityAgentInstallPolicyDto>,
    IRequestHandler<UpdateSecurityAgentInstallPolicyCommand, SecurityAgentInstallPolicyDto>,
    IRequestHandler<GetHostSecurityAgentInstallsQuery, IReadOnlyList<SecurityAgentInstallJobDto>>,
    IRequestHandler<ClearSecurityAgentInstallFlagCommand>
{
    private readonly ISecurityAgentInstallRepository _repository;
    private readonly IUnitOfWork _unitOfWork;

    public SecurityAgentInstallAdminHandlers(ISecurityAgentInstallRepository repository, IUnitOfWork unitOfWork)
    {
        _repository = repository;
        _unitOfWork = unitOfWork;
    }

    public async Task<SecurityAgentInstallPolicyDto> Handle(GetSecurityAgentInstallPolicyQuery request, CancellationToken cancellationToken) =>
        ToDto(await _repository.GetPolicyAsync(cancellationToken));

    public async Task<SecurityAgentInstallPolicyDto> Handle(UpdateSecurityAgentInstallPolicyCommand request, CancellationToken cancellationToken)
    {
        var policy = await _repository.GetPolicyAsync(cancellationToken);
        if (policy is null)
        {
            policy = SecurityAgentInstallPolicy.Create(
                request.Provider, request.InstallsEnabled, request.MaxInstallsPerHour, request.PinnedVersionWindows,
                request.PinnedVersionMacOs, request.PinnedVersionLinux, request.ProvisioningToken, request.ExcludeTerms);
            await _repository.AddPolicyAsync(policy, cancellationToken);
        }
        else
        {
            policy.Update(
                request.Provider, request.InstallsEnabled, request.MaxInstallsPerHour, request.PinnedVersionWindows,
                request.PinnedVersionMacOs, request.PinnedVersionLinux, request.ProvisioningToken, request.ExcludeTerms);
        }

        if (request.ClearProvisioningToken)
        {
            policy.ClearProvisioningToken();
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return ToDto(policy);
    }

    public async Task<IReadOnlyList<SecurityAgentInstallJobDto>> Handle(GetHostSecurityAgentInstallsQuery request, CancellationToken cancellationToken) =>
        (await _repository.GetJobsForHostAsync(request.HostId, cancellationToken))
            .Select(j => new SecurityAgentInstallJobDto(
                j.Id, j.Provider, j.Version, Wire(j.Status), j.Reason, j.Error, j.Attempts, j.FlaggedForIt,
                j.CreatedAtUtc, j.LastStartedUtc, j.InstalledUtc, j.VerifiedUtc, j.RestartRequired))
            .ToList();

    public async Task Handle(ClearSecurityAgentInstallFlagCommand request, CancellationToken cancellationToken)
    {
        var job = await _repository.GetJobAsync(request.JobId, cancellationToken) ?? throw new NotFoundException("No such install job.");
        job.ClearFlag();
        await _unitOfWork.SaveChangesAsync(cancellationToken);
    }

    /// <summary>The wire word: <c>prechecks_failed</c>, not <c>PrechecksFailed</c>.</summary>
    internal static string Wire(Kintsugi.Domain.Enums.SecurityInstallStatus status) => status switch
    {
        Kintsugi.Domain.Enums.SecurityInstallStatus.PrechecksFailed => "prechecks_failed",
        _ => status.ToString().ToLowerInvariant(),
    };

    private static SecurityAgentInstallPolicyDto ToDto(SecurityAgentInstallPolicy? p) =>
        p is null
            ? new SecurityAgentInstallPolicyDto("crowdstrike_falcon", false, SecurityAgentInstallPolicy.DefaultMaxInstallsPerHour, null, null, null, false, SecurityAgentInstallPolicy.DefaultExcludeTerms)
            : new SecurityAgentInstallPolicyDto(
                p.Provider, p.InstallsEnabled, p.MaxInstallsPerHour, p.PinnedVersionWindows, p.PinnedVersionMacOs, p.PinnedVersionLinux,
                !string.IsNullOrWhiteSpace(p.ProvisioningToken), p.ExcludeTerms);
}
