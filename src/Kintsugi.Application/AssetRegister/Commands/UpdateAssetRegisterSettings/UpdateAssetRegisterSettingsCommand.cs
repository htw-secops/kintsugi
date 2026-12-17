using FluentValidation;
using MediatR;
using Kintsugi.Application.AssetRegister.Queries.GetAssetRegisterSettings;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.AssetRegister.Commands.UpdateAssetRegisterSettings;

/// <summary>Saves the asset register settings (<c>PUT /api/admin/asset-register</c>). The pull status fields are the
/// pull's to write and are not part of this.</summary>
/// <param name="EndpointUrl">The register's feed. https only: the ID token is sent to it, minted with this exact string
/// (trimmed) as its audience. There is no separate audience for the pull.</param>
/// <param name="HealthAudience">The audience a host-health caller's token must carry.</param>
/// <param name="HealthCallers">Caller emails allowed to read host health; empty refuses everyone.</param>
/// <param name="HorizonCallers">Caller emails allowed to read the Horizon compliance feed. <b>Null keeps the stored list</b>, so a
/// settings page built before the list existed cannot clear it by saving; an empty list clears it on purpose.</param>
/// <param name="KevCallers">Caller emails allowed to read the known-exploited findings feed. Null keeps the stored list, the same way.</param>
/// <param name="RemovalCallers">Caller emails allowed to ask for a host's removal by serial (IP-1257). Null keeps the stored list, the same way.</param>
public record UpdateAssetRegisterSettingsCommand(
    bool Enabled, string? EndpointUrl, string? HealthAudience, IReadOnlyList<string>? HealthCallers, IReadOnlyList<string>? HorizonCallers = null, IReadOnlyList<string>? KevCallers = null, IReadOnlyList<string>? RemovalCallers = null)
    : IRequest<AssetRegisterSettingsDto>;

public class UpdateAssetRegisterSettingsCommandValidator : AbstractValidator<UpdateAssetRegisterSettingsCommand>
{
    public UpdateAssetRegisterSettingsCommandValidator()
    {
        // These repeat AssetRegisterSettings' own invariants, as the Outlook signature source's validator does: the
        // entity keeps them true whoever writes, and this puts a bad save's message under the right box.
        RuleFor(c => c.EndpointUrl)
            .MaximumLength(AssetRegisterSettings.MaxUrlLength)
            .Must(u => AssetRegisterSettings.IsHttpsUrl(u!.Trim()))
            .WithMessage("Enter an absolute https:// URL: the ID token is sent to it.")
            .When(c => !string.IsNullOrWhiteSpace(c.EndpointUrl));

        RuleFor(c => c.EndpointUrl).NotEmpty().WithMessage("A register URL is required to enable the pull.").When(c => c.Enabled);

        RuleFor(c => c.HealthAudience).MaximumLength(AssetRegisterSettings.MaxUrlLength);

        RuleFor(c => c.HealthCallers)
            .Must(c => c is null || c.Count(e => !string.IsNullOrWhiteSpace(e)) <= AssetRegisterSettings.MaxHealthCallers)
            .WithMessage($"At most {AssetRegisterSettings.MaxHealthCallers} callers.");

        RuleForEach(c => c.HealthCallers)
            .Must(e => string.IsNullOrWhiteSpace(e) || AssetRegisterSettings.IsValidEmail(e))
            .WithMessage("'{PropertyValue}' is not an email address.");

        RuleFor(c => c.HorizonCallers)
            .Must(c => c is null || c.Count(e => !string.IsNullOrWhiteSpace(e)) <= AssetRegisterSettings.MaxHorizonCallers)
            .WithMessage($"At most {AssetRegisterSettings.MaxHorizonCallers} callers.");

        RuleForEach(c => c.HorizonCallers)
            .Must(e => string.IsNullOrWhiteSpace(e) || AssetRegisterSettings.IsValidEmail(e))
            .WithMessage("'{PropertyValue}' is not an email address.");

        RuleFor(c => c.KevCallers)
            .Must(c => c is null || c.Count(e => !string.IsNullOrWhiteSpace(e)) <= AssetRegisterSettings.MaxKevCallers)
            .WithMessage($"At most {AssetRegisterSettings.MaxKevCallers} callers.");

        RuleForEach(c => c.KevCallers)
            .Must(e => string.IsNullOrWhiteSpace(e) || AssetRegisterSettings.IsValidEmail(e))
            .WithMessage("'{PropertyValue}' is not an email address.");

        RuleFor(c => c.RemovalCallers)
            .Must(c => c is null || c.Count(e => !string.IsNullOrWhiteSpace(e)) <= AssetRegisterSettings.MaxRemovalCallers)
            .WithMessage($"At most {AssetRegisterSettings.MaxRemovalCallers} callers.");

        RuleForEach(c => c.RemovalCallers)
            .Must(e => string.IsNullOrWhiteSpace(e) || AssetRegisterSettings.IsValidEmail(e))
            .WithMessage("'{PropertyValue}' is not an email address.");
    }
}

public class UpdateAssetRegisterSettingsCommandHandler : IRequestHandler<UpdateAssetRegisterSettingsCommand, AssetRegisterSettingsDto>
{
    private readonly IAssetRegisterSettingsRepository _repository;
    private readonly ISender _sender;
    private readonly IUnitOfWork _unitOfWork;

    public UpdateAssetRegisterSettingsCommandHandler(IAssetRegisterSettingsRepository repository, ISender sender, IUnitOfWork unitOfWork)
    {
        _repository = repository;
        _sender = sender;
        _unitOfWork = unitOfWork;
    }

    public async Task<AssetRegisterSettingsDto> Handle(UpdateAssetRegisterSettingsCommand request, CancellationToken cancellationToken)
    {
        var settings = await _repository.GetAsync(cancellationToken);
        if (settings is null)
        {
            settings = AssetRegisterSettings.Create(request.Enabled, request.EndpointUrl, request.HealthAudience, request.HealthCallers, request.HorizonCallers, request.KevCallers, request.RemovalCallers);
            await _repository.AddAsync(settings, cancellationToken);
        }
        else
        {
            settings.Update(request.Enabled, request.EndpointUrl, request.HealthAudience, request.HealthCallers, request.HorizonCallers, request.KevCallers, request.RemovalCallers);
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return await _sender.Send(new GetAssetRegisterSettingsQuery(), cancellationToken);
    }
}
