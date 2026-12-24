using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.SecurityAgentInstall;

// The agent-facing half of installing a missing security agent: next -> claim -> installer -> report.
// Wire contract: clients/*-agent/src/install_security_agent.rs (hand-mirrored, see .claude/rules/hand-mirrored-dtos.md).

public record InstallFacts(
    [property: JsonPropertyName("platform")] string Platform,
    [property: JsonPropertyName("architecture")] string Architecture,
    [property: JsonPropertyName("os_name")] string? OsName,
    [property: JsonPropertyName("os_version")] string? OsVersion,
    [property: JsonPropertyName("distro_id")] string? DistroId,
    [property: JsonPropertyName("distro_version")] string? DistroVersion,
    [property: JsonPropertyName("kernel")] string? Kernel,
    [property: JsonPropertyName("package_format")] string? PackageFormat);

public record InstallerDto(
    [property: JsonPropertyName("file_name")] string FileName,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("size_bytes")] long SizeBytes,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("signature")] string? Signature);

/// <summary>
/// The text the server signs for an installer it offers, with the artifact-signing key the agents pinned at enrollment.
/// A Linux .deb carries no vendor signature an agent can check (CrowdStrike's own tooling imports a key for rpm only), so the
/// agent checks this one instead. Mirrors <c>signed_text</c> in each agent's <c>install_security_agent.rs</c>, byte for
/// byte: the provider, version, kind and SHA-256 in it stop a signature being moved to another file or version.
/// </summary>
public static class SecurityAgentInstallSigning
{
    public static string SignedText(string provider, string version, string kind, string sha256) =>
        $"kintsugi-security-installer:v1:{provider}:{version}:{kind}:{sha256}";
}

public record InstallJobDto(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("provider")] string Provider,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("installer")] InstallerDto Installer);

public record NextInstallDto([property: JsonPropertyName("job")] InstallJobDto? Job);

public record NextSecurityAgentInstallCommand(string SerialNumber, [property: JsonPropertyName("facts")] InstallFacts Facts)
    : IRequest<NextInstallDto>, IAgentScopedRequest;

public record ClaimSecurityAgentInstallCommand(string SerialNumber, [property: JsonPropertyName("job_id")] Guid JobId)
    : IRequest<ClaimInstallDto>, IAgentScopedRequest;

/// <summary><c>state</c> is <c>wait</c> or <c>go</c>. The two secrets exist only in a <c>go</c> answer.</summary>
public record ClaimInstallDto(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("customer_id")] string? CustomerId,
    [property: JsonPropertyName("provisioning_token")] string? ProvisioningToken)
{
    public static readonly ClaimInstallDto Wait = new("wait", null, null);

    // A secret must never reach a log line through a record's own ToString.
    public override string ToString() => $"ClaimInstallDto {{ State = {State} }}";
}

public record GetSecurityAgentInstallerQuery(string SerialNumber, [property: JsonPropertyName("job_id")] Guid JobId)
    : IRequest<InstallerFile>, IAgentScopedRequest;

public record InstallerFile(Stream Content, string Sha256, long SizeBytes);

public record ReportSecurityAgentInstallCommand(
    string SerialNumber,
    [property: JsonPropertyName("job_id")] Guid JobId,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("reason")] string? Reason,
    [property: JsonPropertyName("error")] string? Error,
    [property: JsonPropertyName("restart_required")] bool RestartRequired)
    : IRequest, IAgentScopedRequest;

public partial class SecurityAgentInstallValidators
{
    public static readonly IReadOnlySet<string> Statuses = new HashSet<string> { "prechecks_failed", "installed", "failed" };
    public static readonly IReadOnlySet<string> Platforms = new HashSet<string> { "windows", "macos", "linux" };
    public static readonly IReadOnlySet<string> Architectures = new HashSet<string> { "x64", "arm64", "x86", "other" };
    public static readonly IReadOnlySet<string> PackageFormats = new HashSet<string> { "deb", "rpm" };

    [GeneratedRegex(@"^[A-Za-z0-9._\-+: /()]{0,80}$")]
    internal static partial Regex PlainText();
}

public class NextSecurityAgentInstallCommandValidator : AbstractValidator<NextSecurityAgentInstallCommand>
{
    public NextSecurityAgentInstallCommandValidator()
    {
        RuleFor(x => x.SerialNumber).NotEmpty().MaximumLength(128);
        RuleFor(x => x.Facts).NotNull();
        When(x => x.Facts is not null, () =>
        {
            RuleFor(x => x.Facts.Platform).Must(SecurityAgentInstallValidators.Platforms.Contains);
            RuleFor(x => x.Facts.Architecture).Must(SecurityAgentInstallValidators.Architectures.Contains);
            RuleFor(x => x.Facts.PackageFormat).Must(f => f is null || SecurityAgentInstallValidators.PackageFormats.Contains(f));
            foreach (var field in new Func<NextSecurityAgentInstallCommand, string?>[]
            {
                x => x.Facts.OsName, x => x.Facts.OsVersion, x => x.Facts.DistroId, x => x.Facts.DistroVersion, x => x.Facts.Kernel,
            })
            {
                RuleFor(x => field(x)).Must(v => v is null || SecurityAgentInstallValidators.PlainText().IsMatch(v));
            }
        });
    }
}

public class ReportSecurityAgentInstallCommandValidator : AbstractValidator<ReportSecurityAgentInstallCommand>
{
    public ReportSecurityAgentInstallCommandValidator()
    {
        RuleFor(x => x.SerialNumber).NotEmpty().MaximumLength(128);
        RuleFor(x => x.JobId).NotEmpty();
        RuleFor(x => x.Status).Must(SecurityAgentInstallValidators.Statuses.Contains);
        RuleFor(x => x.Reason).Must(r => r is null || SecurityAgentInstallJob.AgentReasons.Contains(r));
        RuleFor(x => x.Reason).NotEmpty().When(x => x.Status != "installed");
        RuleFor(x => x.Error).MaximumLength(SecurityAgentInstallJob.MaxErrorLength);
    }
}

internal static partial class InstallHandlerSupport
{
    public static async Task<Host> HostAsync(IHostRepository hosts, string serial, CancellationToken cancellationToken)
    {
        var host = await hosts.GetBySerialNumberAsync(serial, cancellationToken);
        return host is null || host.DeletedAtUtc is not null
            ? throw new NotFoundException($"No host is registered with serial number '{serial}'.")
            : host;
    }

    public static async Task<SecurityAgentInstallJob> JobOfAsync(
        ISecurityAgentInstallRepository repository, Host host, Guid jobId, CancellationToken cancellationToken)
    {
        var job = await repository.GetJobAsync(jobId, cancellationToken);
        // Another host's job is "not found", not "forbidden": an agent learns nothing about jobs that are not its own.
        return job is null || job.HostId != host.Id ? throw new NotFoundException("No such install job.") : job;
    }

    public static ISecurityAgentInstallProvider ProviderFor(IEnumerable<ISecurityAgentInstallProvider> providers, string id) =>
        providers.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase))
        ?? throw new ExternalServiceException($"No install provider named '{id}' is registered.");

    public static string StorageName(SecurityAgentInstaller installer) => installer.Sha256 + "." + installer.Kind;

    [GeneratedRegex("[0-9a-fA-F]{32}-[0-9a-fA-F]{2}")]
    private static partial Regex CustomerIdShape();

    /// <summary>The installer's words with the customer id and the token taken out. Called with whatever is known; a
    /// value that cannot be fetched means the text is dropped altogether, never stored unscrubbed.</summary>
    public static string? Scrub(string? text, params string?[] secrets)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        foreach (var secret in secrets.Where(s => !string.IsNullOrEmpty(s)))
        {
            text = text.Replace(secret!, "[redacted]", StringComparison.OrdinalIgnoreCase);
        }

        return CustomerIdShape().Replace(text, "[redacted]");
    }
}

public class NextSecurityAgentInstallCommandHandler : IRequestHandler<NextSecurityAgentInstallCommand, NextInstallDto>
{
    private readonly IHostRepository _hosts;
    private readonly ISecurityAgentRepository _agents;
    private readonly ISecurityAgentInstallRepository _repository;
    private readonly IEnumerable<ISecurityAgentInstallProvider> _providers;
    private readonly IUnitOfWork _unitOfWork;
    private readonly TimeProvider _time;
    private readonly IArtifactSigningService _signing;
    private readonly IFalconSettingsRepository _falconSettings;
    private readonly ILogger<NextSecurityAgentInstallCommandHandler> _logger;

    public NextSecurityAgentInstallCommandHandler(
        IHostRepository hosts, ISecurityAgentRepository agents, ISecurityAgentInstallRepository repository,
        IEnumerable<ISecurityAgentInstallProvider> providers, IUnitOfWork unitOfWork, TimeProvider time,
        IArtifactSigningService signing, IFalconSettingsRepository falconSettings, ILogger<NextSecurityAgentInstallCommandHandler> logger)
    {
        _signing = signing;
        _falconSettings = falconSettings;
        _logger = logger;
        _hosts = hosts;
        _agents = agents;
        _repository = repository;
        _providers = providers;
        _unitOfWork = unitOfWork;
        _time = time;
    }

    public async Task<NextInstallDto> Handle(NextSecurityAgentInstallCommand request, CancellationToken cancellationToken)
    {
        var none = new NextInstallDto(null);
        var host = await InstallHandlerSupport.HostAsync(_hosts, request.SerialNumber, cancellationToken);
        var now = _time.GetUtcNow();
        var policy = await _repository.GetPolicyAsync(cancellationToken);
        if (policy is null)
        {
            return none;
        }

        var platform = PlatformBucket.From(host.OperatingSystem);
        if (!string.Equals(platform, request.Facts.Platform, StringComparison.OrdinalIgnoreCase))
        {
            return none;
        }

        var job = (await _repository.GetJobsForHostAsync(host.Id, cancellationToken))
            .FirstOrDefault(j => j.Status == SecurityInstallStatus.Queued && j.NotBeforeUtc <= now);
        if (job is null)
        {
            return none;
        }

        // The CrowdStrike repair route's reinstall ignores the kill switch and the pin, and only those (IP-1342).
        var repairRoute = job.BypassReason is not null;
        if (SecurityAgentInstallPlanner.WhyNot(host, policy, now, repairRoute) is not null)
        {
            return none;
        }

        // The device may have fixed itself, or be in a state nobody should install over: leave it queued, do nothing.
        var row = (await _agents.GetForHostAsync(host.Id, cancellationToken))
            .FirstOrDefault(r => string.Equals(r.Provider, policy.Provider, StringComparison.OrdinalIgnoreCase));
        if (row?.Status != SecurityAgentStatus.Missing)
        {
            return none;
        }

        var facts = request.Facts;
        if (facts.Architecture is not ("x64" or "arm64"))
        {
            job.PrechecksFailed("unsupported_architecture", null);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return none;
        }

        var version = repairRoute ? job.Version : policy.PinnedVersionFor(platform)!;
        InstallerOffer? offer;
        try
        {
            var provider = InstallHandlerSupport.ProviderFor(_providers, policy.Provider);
            offer = await provider.FindInstallerAsync(
                new InstallerQuery(platform, facts.Architecture, facts.DistroId, facts.DistroVersion, facts.PackageFormat, version), cancellationToken);
        }
        catch (ExternalServiceException ex)
        {
            // The vendor cannot be asked right now: fail closed and try again next cycle. The agent still hears "no job" (its
            // contract does not change), but the words are kept where a person looks: on the job and on the Falcon settings.
            var why = InstallHandlerSupport.Scrub(ex.Message) ?? "Falcon could not be asked.";
            _logger.LogWarning("Security agent install job {JobId}: the vendor could not be asked: {Error}", job.Id, why);
            job.NoteVendorError(why);
            (await _falconSettings.GetAsync(cancellationToken))?.RecordConnectionError(why, now);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return none;
        }

        if (offer is not null)
        {
            // The call worked (the client already cleared the settings' error); a stale job error goes too.
            job.NoteVendorError("");
        }

        if (offer is null)
        {
            job.PrechecksFailed(platform == PlatformBucket.Linux ? "unsupported_distro" : "unsupported_os", null);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return none;
        }

        var installer = await _repository.FindInstallerAsync(policy.Provider, offer.Sha256, cancellationToken);
        if (installer is null)
        {
            installer = SecurityAgentInstaller.Create(policy.Provider, platform, offer.Version, offer.Kind, offer.FileName, offer.Sha256, offer.SizeBytes);
            await _repository.AddInstallerAsync(installer, cancellationToken);
        }

        if (installer.RejectedReason is not null)
        {
            job.Fail("hash_mismatch", "The server's copy of the installer did not match the vendor's hash and was refused.", now);
        }
        else
        {
            job.AssignInstaller(installer.Id);
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);

        // Offered only once the server holds a verified copy. A first request starts the download in the background.
        if (!installer.Cached || installer.RejectedReason is not null)
        {
            return none;
        }

        var signature = _signing.Sign(SecurityAgentInstallSigning.SignedText(job.Provider, job.Version, installer.Kind, installer.Sha256));
        return new NextInstallDto(new InstallJobDto(job.Id, job.Provider, job.Version,
            new InstallerDto(installer.FileName, installer.Sha256, installer.SizeBytes, installer.Kind, signature)));
    }
}

public class ClaimSecurityAgentInstallCommandHandler : IRequestHandler<ClaimSecurityAgentInstallCommand, ClaimInstallDto>
{
    private readonly IHostRepository _hosts;
    private readonly ISecurityAgentInstallRepository _repository;
    private readonly IEnumerable<ISecurityAgentInstallProvider> _providers;
    private readonly IUnitOfWork _unitOfWork;
    private readonly TimeProvider _time;

    public ClaimSecurityAgentInstallCommandHandler(
        IHostRepository hosts, ISecurityAgentInstallRepository repository, IEnumerable<ISecurityAgentInstallProvider> providers,
        IUnitOfWork unitOfWork, TimeProvider time)
    {
        _hosts = hosts;
        _repository = repository;
        _providers = providers;
        _unitOfWork = unitOfWork;
        _time = time;
    }

    public async Task<ClaimInstallDto> Handle(ClaimSecurityAgentInstallCommand request, CancellationToken cancellationToken)
    {
        var host = await InstallHandlerSupport.HostAsync(_hosts, request.SerialNumber, cancellationToken);
        var job = await InstallHandlerSupport.JobOfAsync(_repository, host, request.JobId, cancellationToken);
        var now = _time.GetUtcNow();
        var policy = await _repository.GetPolicyAsync(cancellationToken);

        // The kill switch is checked here too: a job queued before it was thrown must not start.
        if (job.Status != SecurityInstallStatus.Queued || job.NotBeforeUtc > now
            || policy is null || SecurityAgentInstallPlanner.WhyNot(host, policy, now, job.BypassReason is not null) is not null)
        {
            return ClaimInstallDto.Wait;
        }

        if (await _repository.CountStartedSinceAsync(now.AddHours(-1), cancellationToken) >= policy.MaxInstallsPerHour)
        {
            return ClaimInstallDto.Wait;
        }

        string customerId;
        try
        {
            customerId = await InstallHandlerSupport.ProviderFor(_providers, job.Provider).GetCustomerIdAsync(cancellationToken);
        }
        catch (ExternalServiceException)
        {
            return ClaimInstallDto.Wait;
        }

        job.Start(now);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return new ClaimInstallDto("go", customerId, policy.ProvisioningToken);
    }
}

public class GetSecurityAgentInstallerQueryHandler : IRequestHandler<GetSecurityAgentInstallerQuery, InstallerFile>
{
    private readonly IHostRepository _hosts;
    private readonly ISecurityAgentInstallRepository _repository;
    private readonly IAgentPackageStorage _storage;

    public GetSecurityAgentInstallerQueryHandler(IHostRepository hosts, ISecurityAgentInstallRepository repository, IAgentPackageStorage storage)
    {
        _hosts = hosts;
        _repository = repository;
        _storage = storage;
    }

    public async Task<InstallerFile> Handle(GetSecurityAgentInstallerQuery request, CancellationToken cancellationToken)
    {
        var host = await InstallHandlerSupport.HostAsync(_hosts, request.SerialNumber, cancellationToken);
        var job = await InstallHandlerSupport.JobOfAsync(_repository, host, request.JobId, cancellationToken);
        var installer = job.InstallerId is { } id ? await _repository.GetInstallerAsync(id, cancellationToken) : null;

        // Only while the job is installing (the claim happened), and only a copy whose hash matched.
        if (job.Status != SecurityInstallStatus.Installing || installer is not { Cached: true, RejectedReason: null })
        {
            throw new ConflictException("This install job is not waiting for its installer.");
        }

        return new InstallerFile(_storage.OpenRead(SecurityInstallerStorage.Directory, InstallHandlerSupport.StorageName(installer)), installer.Sha256, installer.SizeBytes);
    }
}

public static class SecurityInstallerStorage
{
    /// <summary>The directory (under the agent packages volume) that holds vendor installers, named after their hash.</summary>
    public const string Directory = "security-installers";
}

public class ReportSecurityAgentInstallCommandHandler : IRequestHandler<ReportSecurityAgentInstallCommand>
{
    private readonly IHostRepository _hosts;
    private readonly ISecurityAgentInstallRepository _repository;
    private readonly IEnumerable<ISecurityAgentInstallProvider> _providers;
    private readonly IAgentPackageStorage _storage;
    private readonly IUnitOfWork _unitOfWork;
    private readonly TimeProvider _time;

    public ReportSecurityAgentInstallCommandHandler(
        IHostRepository hosts, ISecurityAgentInstallRepository repository, IEnumerable<ISecurityAgentInstallProvider> providers,
        IAgentPackageStorage storage, IUnitOfWork unitOfWork, TimeProvider time)
    {
        _hosts = hosts;
        _repository = repository;
        _providers = providers;
        _storage = storage;
        _unitOfWork = unitOfWork;
        _time = time;
    }

    public async Task Handle(ReportSecurityAgentInstallCommand request, CancellationToken cancellationToken)
    {
        var host = await InstallHandlerSupport.HostAsync(_hosts, request.SerialNumber, cancellationToken);
        var job = await InstallHandlerSupport.JobOfAsync(_repository, host, request.JobId, cancellationToken);
        var now = _time.GetUtcNow();

        // Prechecks run before the claim, so that report arrives for a queued job; the others for one that is installing.
        var expected = request.Status == "prechecks_failed" ? SecurityInstallStatus.Queued : SecurityInstallStatus.Installing;
        if (job.Status != expected)
        {
            throw new ConflictException("This install job is not in a state that takes that report.");
        }

        var error = await ScrubbedAsync(request.Error, job, cancellationToken);
        switch (request.Status)
        {
            case "prechecks_failed":
                job.PrechecksFailed(request.Reason!, error);
                break;
            case "installed":
                job.Installed(request.RestartRequired, now);
                break;
            default:
                job.Fail(request.Reason!, error, now);
                if (request.Reason == "hash_mismatch" && job.InstallerId is { } id && await _repository.GetInstallerAsync(id, cancellationToken) is { } installer)
                {
                    // The device saw different bytes than the server checked: drop the stored copy so it is fetched and checked again.
                    _storage.Delete(SecurityInstallerStorage.Directory, InstallHandlerSupport.StorageName(installer));
                    installer.Forget();
                }

                break;
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);
    }

    private async Task<string?> ScrubbedAsync(string? error, SecurityAgentInstallJob job, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return null;
        }

        try
        {
            var customerId = await InstallHandlerSupport.ProviderFor(_providers, job.Provider).GetCustomerIdAsync(cancellationToken);
            var policy = await _repository.GetPolicyAsync(cancellationToken);
            return InstallHandlerSupport.Scrub(error, customerId, policy?.ProvisioningToken);
        }
        catch (ExternalServiceException)
        {
            return null; // cannot check the text for secrets, so none of it is kept
        }
    }
}
