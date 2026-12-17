using FluentValidation;
using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Application.Wifi;

/// <summary>
/// Adds a network (<paramref name="Id"/> null) or changes one. Saving is what signs it, so only a signed-in administrator can,
/// and <paramref name="SavedBy"/> comes from the session, never the body. On an update a null or empty
/// <paramref name="Passphrase"/> keeps the stored one; on create it is required.
/// </summary>
/// <param name="HostNames">The pilot list, by host name. All of them must be registered devices a network can be served to,
/// or nothing is saved.</param>
public record SaveWifiNetworkCommand(
    Guid? Id,
    string Ssid,
    WifiSecurity Security,
    string? Passphrase,
    bool Hidden,
    bool Windows,
    bool MacOs,
    bool Linux,
    bool Everyone,
    IReadOnlyList<string> HostNames,
    IReadOnlyList<string> Replaces,
    string? SavedBy) : IRequest<WifiNetworkDto>
{
    /// <summary>A record's generated ToString prints every property, and this one holds the passphrase.</summary>
    public override string ToString() => $"SaveWifiNetworkCommand {{ Id = {Id} }}";
}

/// <summary>Deletes a network. Every device that has it forgets it at its next check-in, because the agent removes any
/// profile on its own list that is no longer served.</summary>
public record DeleteWifiNetworkCommand(Guid Id) : IRequest;

public class SaveWifiNetworkCommandValidator : AbstractValidator<SaveWifiNetworkCommand>
{
    public SaveWifiNetworkCommandValidator()
    {
        // The domain's own rules, repeated so a bad request is a 400 with the message and never a 500.
        RuleFor(c => c.Ssid).NotNull().Custom((ssid, context) =>
        {
            try
            {
                WifiNetwork.ValidateSsid(ssid ?? "");
            }
            catch (DomainException ex)
            {
                context.AddFailure(ex.Message);
            }
        });
        RuleFor(c => c.Security).IsInEnum();
        RuleFor(c => c.Passphrase).Must(p => string.IsNullOrEmpty(p) || (p.Length is >= WifiNetwork.MinPassphraseLength and <= WifiNetwork.MaxPassphraseLength))
            .WithMessage($"The password must be {WifiNetwork.MinPassphraseLength} to {WifiNetwork.MaxPassphraseLength} characters.")
            .Must(p => string.IsNullOrEmpty(p) || p.All(c => c >= ' ' && c <= '~'))
            .WithMessage("The password can use only printable ASCII characters.");
        RuleFor(c => c).Must(c => c.Windows || c.MacOs || c.Linux).WithMessage("Pick at least one platform: Windows, macOS or Linux.");
        RuleFor(c => c.Replaces).NotNull().Must(r => r is null || r.Count <= WifiNetwork.MaxReplaces)
            .WithMessage($"A network can replace at most {WifiNetwork.MaxReplaces} others.");
        RuleFor(c => c.HostNames).NotNull().Must(h => h is null || h.Count <= WifiNetwork.MaxAssignedHosts)
            .WithMessage($"The pilot list can hold at most {WifiNetwork.MaxAssignedHosts} devices.");
    }
}

public class SaveWifiNetworkCommandHandler : IRequestHandler<SaveWifiNetworkCommand, WifiNetworkDto>
{
    private readonly IWifiNetworkRepository _networks;
    private readonly IHostRepository _hosts;
    private readonly IArtifactSigningService _signing;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ISender _sender;

    public SaveWifiNetworkCommandHandler(
        IWifiNetworkRepository networks, IHostRepository hosts, IArtifactSigningService signing, IUnitOfWork unitOfWork, ISender sender)
    {
        _networks = networks;
        _hosts = hosts;
        _signing = signing;
        _unitOfWork = unitOfWork;
        _sender = sender;
    }

    public async Task<WifiNetworkDto> Handle(SaveWifiNetworkCommand request, CancellationToken cancellationToken)
    {
        var existing = request.Id is { } id
            ? await _networks.GetAsync(id, cancellationToken) ?? throw new NotFoundException($"No Wi-Fi network with id '{id}'.")
            : null;

        var same = await _networks.FindBySsidAsync(request.Ssid, cancellationToken);
        if (same is not null && same.Id != existing?.Id)
        {
            throw new ConflictException($"There is already a network called '{same.Ssid}' (names are compared ignoring case).");
        }

        var hostIds = await ResolveHostsAsync(request.HostNames, cancellationToken);

        WifiNetwork network;
        if (existing is null)
        {
            network = WifiNetwork.Create(
                request.Ssid, request.Security, request.Passphrase, request.Hidden, request.Windows, request.MacOs, request.Linux,
                request.Everyone, hostIds, request.Replaces, request.SavedBy);
            await _networks.AddAsync(network, cancellationToken);
        }
        else
        {
            existing.Update(
                request.Ssid, request.Security, request.Passphrase, request.Hidden, request.Windows, request.MacOs, request.Linux,
                request.Everyone, hostIds, request.Replaces, request.SavedBy);
            network = existing;
        }

        // Re-signed on every save: the revision, and so the text, may have moved.
        network.SetSignature(_signing.Sign(network.CanonicalText()));
        try
        {
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (_unitOfWork.IsUniqueViolation(ex))
        {
            // Two saves of one SSID at the same moment both pass the lookup above; the lower(ssid) index is what stops the
            // second, and it is the same clash, so it is the same 409 rather than a 500.
            _unitOfWork.DiscardChanges();
            throw new ConflictException($"There is already a network called '{request.Ssid}' (names are compared ignoring case).");
        }

        return await _sender.Send(new GetWifiNetworkQuery(network.Id), cancellationToken);
    }

    /// <summary>Host names to ids, all or nothing: saving "most of" a list someone typed would quietly leave a device out.</summary>
    private async Task<List<Guid>> ResolveHostsAsync(IEnumerable<string> names, CancellationToken cancellationToken)
    {
        var ids = new List<Guid>();
        var unknown = new List<string>();
        var ineligible = new List<string>();
        foreach (var name in names.Select(n => n.Trim()).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var host = await _hosts.GetByHostnameAsync(name, cancellationToken);
            if (host is null || host.DeletedAtUtc is not null)
            {
                unknown.Add(name);
            }
            else if (!WifiAssignment.IsEligible(host))
            {
                ineligible.Add($"{name} ({host.OperatingSystem ?? "unknown OS"})");
            }
            else
            {
                ids.Add(host.Id);
            }
        }

        var problems = new List<string>();
        if (unknown.Count > 0)
        {
            problems.Add("No device is registered as: " + string.Join(", ", unknown) + ".");
        }

        if (ineligible.Count > 0)
        {
            problems.Add("Wi-Fi goes only to Windows, macOS and Linux devices, not servers, and these are not: " + string.Join(", ", ineligible) + ".");
        }

        return problems.Count > 0 ? throw new DomainException(string.Join(" ", problems) + " Nothing was saved.") : ids;
    }
}

public class DeleteWifiNetworkCommandHandler : IRequestHandler<DeleteWifiNetworkCommand>
{
    private readonly IWifiNetworkRepository _networks;
    private readonly IUnitOfWork _unitOfWork;

    public DeleteWifiNetworkCommandHandler(IWifiNetworkRepository networks, IUnitOfWork unitOfWork)
    {
        _networks = networks;
        _unitOfWork = unitOfWork;
    }

    public async Task Handle(DeleteWifiNetworkCommand request, CancellationToken cancellationToken)
    {
        var network = await _networks.GetAsync(request.Id, cancellationToken)
            ?? throw new NotFoundException($"No Wi-Fi network with id '{request.Id}'.");

        _networks.RemoveStates(await _networks.GetStatesForNetworkAsync(network.Id, cancellationToken));
        _networks.Remove(network);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
    }
}
