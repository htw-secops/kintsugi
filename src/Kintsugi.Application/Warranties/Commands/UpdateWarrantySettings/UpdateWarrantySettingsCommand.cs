using FluentValidation;
using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Warranties.Queries.GetWarrantySettings;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Warranties.Commands.UpdateWarrantySettings;

/// <summary>
/// Saves the warranty lookup settings (<c>PUT /api/admin/warranty-settings</c>). A blank secret keeps the stored one.
/// Saving with the lookup on starts a run within a minute, so whoever pasted the credentials sees whether they work.
/// </summary>
public record UpdateWarrantySettingsCommand(
    bool Enabled,
    string? HpClientId,
    string? HpClientSecret,
    string? SurfaceTenantId,
    string? SurfaceClientId,
    string? SurfaceClientSecret,
    string? SurfaceSubscriptionKey,
    string? SnipeItUrl = null,
    string? SnipeItToken = null) : IRequest<WarrantySettingsDto>;

public class UpdateWarrantySettingsCommandValidator : AbstractValidator<UpdateWarrantySettingsCommand>
{
    public UpdateWarrantySettingsCommandValidator()
    {
        RuleFor(c => c.HpClientId).MaximumLength(WarrantySettings.MaxIdLength);
        RuleFor(c => c.SurfaceTenantId).MaximumLength(WarrantySettings.MaxIdLength);
        RuleFor(c => c.SurfaceClientId).MaximumLength(WarrantySettings.MaxIdLength);
        RuleFor(c => c.HpClientSecret).MaximumLength(WarrantySettings.MaxSecretLength);
        RuleFor(c => c.SurfaceClientSecret).MaximumLength(WarrantySettings.MaxSecretLength);
        RuleFor(c => c.SurfaceSubscriptionKey).MaximumLength(WarrantySettings.MaxSecretLength);
        RuleFor(c => c.SnipeItToken).MaximumLength(4000);
        RuleFor(c => c.SnipeItUrl)
            .MaximumLength(WarrantySettings.MaxUrlLength)
            .Must(u => WarrantySettings.IsHttpsUrl(u!.Trim()))
            .WithMessage("Enter the Snipe-IT address as an absolute https:// URL: the API token is sent to it.")
            .When(c => !string.IsNullOrWhiteSpace(c.SnipeItUrl));

        // The tenant id goes into the token URL's path, so anything but a GUID or a domain name is refused here.
        RuleFor(c => c.SurfaceTenantId)
            .Matches("^[A-Za-z0-9.-]+$")
            .WithMessage("Enter the directory (tenant) ID, a GUID, or the tenant's domain.")
            .When(c => !string.IsNullOrWhiteSpace(c.SurfaceTenantId));
    }
}

public class UpdateWarrantySettingsCommandHandler : IRequestHandler<UpdateWarrantySettingsCommand, WarrantySettingsDto>
{
    private readonly IWarrantySettingsRepository _repository;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IWarrantyLookupTrigger _trigger;
    private readonly ISender _sender;

    public UpdateWarrantySettingsCommandHandler(
        IWarrantySettingsRepository repository, IUnitOfWork unitOfWork, IWarrantyLookupTrigger trigger, ISender sender)
    {
        _repository = repository;
        _unitOfWork = unitOfWork;
        _trigger = trigger;
        _sender = sender;
    }

    public async Task<WarrantySettingsDto> Handle(UpdateWarrantySettingsCommand r, CancellationToken cancellationToken)
    {
        var settings = await _repository.GetAsync(cancellationToken);
        if (settings is null)
        {
            settings = WarrantySettings.Create(
                r.Enabled, r.HpClientId, r.HpClientSecret, r.SurfaceTenantId, r.SurfaceClientId, r.SurfaceClientSecret, r.SurfaceSubscriptionKey,
                r.SnipeItUrl, r.SnipeItToken);
            await _repository.AddAsync(settings, cancellationToken);
        }
        else
        {
            settings.Update(
                r.Enabled, r.HpClientId, r.HpClientSecret, r.SurfaceTenantId, r.SurfaceClientId, r.SurfaceClientSecret, r.SurfaceSubscriptionKey,
                r.SnipeItUrl, r.SnipeItToken);
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);

        if (settings.Enabled)
        {
            _trigger.Wake();
        }

        return await _sender.Send(new GetWarrantySettingsQuery(), cancellationToken);
    }
}
