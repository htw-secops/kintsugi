using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Application.Laps;

/// <param name="UpdatedBy">The signed-in administrator, set by the controller from the session and never read from the body.</param>
public record UpdateLapsSettingsCommand(
    LapsMode Mode,
    IReadOnlyList<Guid> PilotHostIds,
    string AccountName,
    IReadOnlyList<string> RetireAccounts,
    bool AllowRetire,
    int RotateAfterDays,
    int RotateAfterRevealHours,
    string KmsKeyVersion,
    string UpdatedBy) : IRequest<LapsSettingsDto>;

public class UpdateLapsSettingsCommandValidator : AbstractValidator<UpdateLapsSettingsCommand>
{
    public UpdateLapsSettingsCommandValidator()
    {
        RuleFor(x => x.Mode).IsInEnum();
        RuleFor(x => x.UpdatedBy).NotEmpty();
        RuleFor(x => x.PilotHostIds).NotNull().Must(p => p.Count <= LapsSettings.MaxPilotHosts).WithMessage($"At most {LapsSettings.MaxPilotHosts} pilot hosts.");
        RuleFor(x => x.RetireAccounts).NotNull();
        RuleFor(x => x.RotateAfterDays).InclusiveBetween(LapsSettings.MinRotateAfterDays, LapsSettings.MaxRotateAfterDays);
        RuleFor(x => x.RotateAfterRevealHours).InclusiveBetween(LapsSettings.MinRotateAfterRevealHours, LapsSettings.MaxRotateAfterRevealHours);

        // Named, so the form can say which one is missing rather than that "the policy is incomplete".
        RuleFor(x => x.AccountName).NotEmpty().When(x => x.Mode != LapsMode.Off)
            .WithMessage("Set the account name before turning local admin rotation on.");
        RuleFor(x => x.KmsKeyVersion).NotEmpty().When(x => x.Mode != LapsMode.Off)
            .WithMessage("Set the KMS key version before turning local admin rotation on.");
        RuleFor(x => x.AccountName).Must(n => LapsSettings.IsValidAccountName(n.Trim())).When(x => !string.IsNullOrWhiteSpace(x.AccountName))
            .WithMessage("The account name must be 1 to 20 lower-case letters, digits, '_' or '-', start with a letter or '_', and not be a built-in account.");
        RuleFor(x => x.KmsKeyVersion).Must(v => LapsSettings.IsValidKeyVersion(v.Trim())).When(x => !string.IsNullOrWhiteSpace(x.KmsKeyVersion))
            .WithMessage("The KMS key version is the full name: projects/…/locations/…/keyRings/…/cryptoKeys/…/cryptoKeyVersions/N.");
        RuleFor(x => x.RetireAccounts).Must(r => r.Count <= LapsSettings.MaxRetireAccounts)
            .WithMessage($"At most {LapsSettings.MaxRetireAccounts} accounts can be on the retire list.")
            .When(x => x.RetireAccounts is not null);
    }
}

public class UpdateLapsSettingsCommandHandler : IRequestHandler<UpdateLapsSettingsCommand, LapsSettingsDto>
{
    private readonly ILapsRepository _repository;
    private readonly ILapsKeyService _keys;
    private readonly IArtifactSigningService _signing;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ILogger<UpdateLapsSettingsCommandHandler> _logger;

    public UpdateLapsSettingsCommandHandler(
        ILapsRepository repository, ILapsKeyService keys, IArtifactSigningService signing, IUnitOfWork unitOfWork,
        ILogger<UpdateLapsSettingsCommandHandler> logger)
    {
        _logger = logger;
        _repository = repository;
        _keys = keys;
        _signing = signing;
        _unitOfWork = unitOfWork;
    }

    public async Task<LapsSettingsDto> Handle(UpdateLapsSettingsCommand request, CancellationToken cancellationToken)
    {
        var settings = await _repository.GetSettingsAsync(cancellationToken);
        var isNew = settings is null;
        settings ??= LapsSettings.Create();

        var account = request.AccountName.Trim();
        var version = request.KmsKeyVersion.Trim();
        var retire = request.RetireAccounts.Select(n => n.Trim().ToLowerInvariant()).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).ToList();

        // The public key is fetched when the key version is saved, not on every save: saving the intervals must work with KMS
        // unreachable. Under docker compose there is no KMS at all, so a save naming a key fails here with the service's own
        // message, and a save with Mode Off and no key still works.
        var pem = string.Empty;
        var algorithm = string.Empty;
        if (version.Length > 0)
        {
            // Reused only when the stored policy still verifies. A database edit that swapped the PEM leaves a signature over the
            // old text, so without this check the next routine save would sign the attacker's key: the laundering the signature
            // exists to stop. A policy that fails (or was never signed) fetches the key from KMS again.
            var storedVerifies = version == settings.KmsKeyVersion && settings.PublicKeyPem.Length > 0
                && settings.PolicySignature.Length > 0 && _signing.Verify(settings.CanonicalText(), settings.PolicySignature);
            if (version == settings.KmsKeyVersion && settings.PublicKeyPem.Length > 0 && !storedVerifies)
            {
                _logger.LogWarning("The stored local admin policy failed signature verification; fetching the public key from KMS again");
            }

            if (storedVerifies)
            {
                pem = settings.PublicKeyPem;
                algorithm = settings.KeyAlgorithm;
            }
            else
            {
                var key = await _keys.GetPublicKeyAsync(version, cancellationToken);
                if (!LapsSettings.AllowedKeyAlgorithms.Contains(key.Algorithm))
                {
                    throw new DomainException(
                        $"That key version uses {key.Algorithm}. Local admin passwords need RSA_DECRYPT_OAEP_3072_SHA256 or RSA_DECRYPT_OAEP_4096_SHA256.");
                }

                pem = key.Pem.Replace("\r\n", "\n").TrimEnd('\n', '\r');
                if (pem.Length == 0 || pem.Length > LapsSettings.MaxPublicKeyPemLength)
                {
                    throw new DomainException("KMS returned a public key this server cannot use.");
                }

                algorithm = key.Algorithm;
            }
        }

        // Re-signed on every save, whatever changed: an agent verifies the whole policy, and a policy edited any other way
        // carries a signature over the old text and is refused.
        var signature = account.Length > 0 && version.Length > 0 && pem.Length > 0
            ? _signing.Sign(LapsSettings.CanonicalTextFor(account, request.AllowRetire, retire, version, pem)) ?? string.Empty
            : string.Empty;

        settings.Apply(
            request.Mode, request.PilotHostIds, account, retire, request.AllowRetire, request.RotateAfterDays, request.RotateAfterRevealHours,
            version, pem, algorithm, signature, request.UpdatedBy, DateTimeOffset.UtcNow);

        if (isNew)
        {
            await _repository.AddSettingsAsync(settings, cancellationToken);
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return LapsSettingsDto.From(settings);
    }
}

public record GetLapsSettingsQuery : IRequest<LapsSettingsDto>;

public class GetLapsSettingsQueryHandler : IRequestHandler<GetLapsSettingsQuery, LapsSettingsDto>
{
    private readonly ILapsRepository _repository;

    public GetLapsSettingsQueryHandler(ILapsRepository repository) => _repository = repository;

    public async Task<LapsSettingsDto> Handle(GetLapsSettingsQuery request, CancellationToken cancellationToken) =>
        LapsSettingsDto.From(await _repository.GetSettingsAsync(cancellationToken) ?? LapsSettings.Defaults());
}
