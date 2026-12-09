using System.Security.Cryptography;
using FluentValidation;
using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Application.Printers;

/// <summary>
/// Adds a printer (<paramref name="Id"/> null) or changes one. Saving is what signs it, so only a signed-in administrator
/// can, and <paramref name="SavedBy"/> comes from the session, never the body.
/// </summary>
/// <param name="HostNames">The PCs on the printer's list, by host name. All of them must be registered Windows PCs, or
/// nothing is saved.</param>
/// <param name="PrintDefaults">A print ticket captured from a queue set up by hand (<see cref="Printer.PrintDefaults"/>), or
/// null for none.</param>
public record SavePrinterCommand(
    Guid? Id,
    string Name,
    string Address,
    Guid DriverPackageId,
    string DriverName,
    bool Color,
    PrinterDuplex Duplex,
    string Paper,
    PrinterSecurePrint SecurePrint,
    IReadOnlyList<string> Replaces,
    string? Office,
    IReadOnlyList<string> Networks,
    bool NetworksActive,
    IReadOnlyList<string> HostNames,
    string? SavedBy,
    string? PrintDefaults = null) : IRequest<PrintersScreenDto>;

/// <summary>Deletes a printer. Every PC that has it removes the queue at its next check-in, because the agent removes any
/// queue it manages that it is no longer served.</summary>
public record DeletePrinterCommand(Guid Id) : IRequest<PrintersScreenDto>;

/// <summary>Adds a driver package to the library. <paramref name="Content"/> must be seekable: it is hashed before it
/// is stored, so it can be stored under its hash.</summary>
public record AddPrinterDriverPackageCommand(string FileName, Stream Content, string? UploadedBy) : IRequest<PrintersScreenDto>;

/// <summary>Deletes a driver package no printer uses. Refused (409) while one does.</summary>
public record DeletePrinterDriverPackageCommand(Guid Id) : IRequest<PrintersScreenDto>;

/// <summary>Replaces HTW's own internet addresses, which a PC must be reaching the server from before a printer's network
/// can match it (<see cref="PrinterSettings.Admits"/>). Each is an address or a network; an empty list turns the check
/// off. Refused (400), saving nothing, if any one is neither.</summary>
public record SaveOfficePublicAddressesCommand(IReadOnlyList<string> Addresses) : IRequest<PrintersScreenDto>;

/// <summary>The folder under the agent packages volume that holds driver packages, each named after its hash.</summary>
public static class PrinterDriverStorage
{
    public const string Directory = "printer-drivers";
}

public class SavePrinterCommandValidator : AbstractValidator<SavePrinterCommand>
{
    public SavePrinterCommandValidator()
    {
        RuleFor(c => c.Name).NotEmpty().MaximumLength(Printer.MaxNameLength);
        RuleFor(c => c.Address).NotEmpty().MaximumLength(Printer.MaxAddressLength);
        RuleFor(c => c.DriverName).NotEmpty().MaximumLength(Printer.MaxDriverNameLength);
        RuleFor(c => c.DriverPackageId).NotEmpty();
        RuleFor(c => c.Duplex).IsInEnum();
        RuleFor(c => c.SecurePrint).IsInEnum();
        RuleFor(c => c.Paper).NotEmpty().MaximumLength(16);
        RuleFor(c => c.Office).MaximumLength(Printer.MaxOfficeLength);
        RuleFor(c => c.Replaces).NotNull().Must(r => r is null || r.Count <= Printer.MaxReplaces)
            .WithMessage($"A printer can replace at most {Printer.MaxReplaces} queues.");
        RuleFor(c => c.Networks).NotNull().Must(n => n is null || n.Count <= Printer.MaxNetworks)
            .WithMessage($"A printer can have at most {Printer.MaxNetworks} networks.");
        RuleFor(c => c.HostNames).NotNull().Must(h => h is null || h.Count <= 5000)
            .WithMessage("At most 5000 PCs can be on a printer's list.");
        RuleFor(c => c.PrintDefaults).MaximumLength(Printer.MaxPrintDefaultsLength);
    }
}

public class SaveOfficePublicAddressesCommandValidator : AbstractValidator<SaveOfficePublicAddressesCommand>
{
    public SaveOfficePublicAddressesCommandValidator()
    {
        RuleFor(c => c.Addresses).NotNull().Must(a => a is null || a.Count <= PrinterSettings.MaxOfficeAddresses)
            .WithMessage($"At most {PrinterSettings.MaxOfficeAddresses} office addresses.");
    }
}

public class SaveOfficePublicAddressesCommandHandler : IRequestHandler<SaveOfficePublicAddressesCommand, PrintersScreenDto>
{
    private readonly IPrinterRepository _printers;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ISender _sender;

    public SaveOfficePublicAddressesCommandHandler(IPrinterRepository printers, IUnitOfWork unitOfWork, ISender sender)
    {
        _printers = printers;
        _unitOfWork = unitOfWork;
        _sender = sender;
    }

    public async Task<PrintersScreenDto> Handle(SaveOfficePublicAddressesCommand request, CancellationToken cancellationToken)
    {
        var settings = await _printers.GetSettingsAsync(cancellationToken);
        if (settings is null)
        {
            await _printers.AddSettingsAsync(PrinterSettings.Create(request.Addresses), cancellationToken);
        }
        else
        {
            settings.Update(request.Addresses);
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return await _sender.Send(new GetPrintersQuery(), cancellationToken);
    }
}

/// <summary>What more than one printer command checks the same way.</summary>
internal static class PrinterRules
{
    /// <summary>Host names to ids, all or nothing: saving "most of" a list someone typed would quietly leave a PC out.
    /// Only a PC the printer could be served to counts, since naming any other would be a silent no-op.</summary>
    public static async Task<List<Guid>> ResolveHostsAsync(IHostRepository hosts, IEnumerable<string> names, CancellationToken cancellationToken)
    {
        var ids = new List<Guid>();
        var unknown = new List<string>();
        var ineligible = new List<string>();
        foreach (var name in names.Select(n => n.Trim()).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var host = await hosts.GetByHostnameAsync(name, cancellationToken);
            if (host is null || host.DeletedAtUtc is not null)
            {
                unknown.Add(name);
            }
            else if (!PrinterAssignment.IsEligible(host))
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
            problems.Add("No host is registered as: " + string.Join(", ", unknown) + ".");
        }

        if (ineligible.Count > 0)
        {
            problems.Add("Printers go only to Windows PCs, not Windows Server, and these are not: " + string.Join(", ", ineligible) + ".");
        }

        return problems.Count > 0 ? throw new DomainException(string.Join(" ", problems) + " Nothing was saved.") : ids;
    }

    /// <summary>Signs the printer's canonical text, and its print defaults when it has some. Only ever called from an
    /// administrator's save or import.</summary>
    public static void Sign(Printer printer, PrinterDriverPackage package, IArtifactSigningService signing)
    {
        printer.SetSignature(signing.Sign(printer.CanonicalText(package.Sha256)));
        printer.SetPrintDefaultsSignature(printer.PrintDefaultsCanonicalText() is { } text ? signing.Sign(text) : null);
    }
}

public class SavePrinterCommandHandler : IRequestHandler<SavePrinterCommand, PrintersScreenDto>
{
    private readonly IPrinterRepository _printers;
    private readonly IHostRepository _hosts;
    private readonly IArtifactSigningService _signing;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ISender _sender;

    public SavePrinterCommandHandler(
        IPrinterRepository printers, IHostRepository hosts, IArtifactSigningService signing, IUnitOfWork unitOfWork, ISender sender)
    {
        _printers = printers;
        _hosts = hosts;
        _signing = signing;
        _unitOfWork = unitOfWork;
        _sender = sender;
    }

    public async Task<PrintersScreenDto> Handle(SavePrinterCommand request, CancellationToken cancellationToken)
    {
        var package = await _printers.GetPackageAsync(request.DriverPackageId, cancellationToken)
            ?? throw new NotFoundException($"No driver package with id '{request.DriverPackageId}'.");

        // Checked before anything changes, so a bad ticket saves nothing.
        var printDefaults = Printer.NormalisePrintDefaults(request.PrintDefaults);

        var existing = request.Id is { } id
            ? await _printers.GetAsync(id, cancellationToken) ?? throw new NotFoundException($"No printer with id '{id}'.")
            : null;

        var sameName = await _printers.FindByNameAsync(request.Name.Trim(), cancellationToken);
        if (sameName is not null && sameName.Id != existing?.Id)
        {
            throw new ConflictException($"There is already a printer called '{sameName.Name}'.");
        }

        var hostIds = await PrinterRules.ResolveHostsAsync(_hosts, request.HostNames, cancellationToken);

        Printer printer;
        if (existing is null)
        {
            printer = Printer.Create(
                request.Name, request.Address, package, request.DriverName, request.Color, request.Duplex, request.Paper, request.SecurePrint,
                request.Replaces, request.Office, request.Networks, request.NetworksActive, hostIds, request.SavedBy);
            await _printers.AddAsync(printer, cancellationToken);
        }
        else
        {
            var dropped = existing.AssignedHostIds.Except(hostIds).ToHashSet();
            existing.Update(
                request.Name, request.Address, package, request.DriverName, request.Color, request.Duplex, request.Paper, request.SecurePrint,
                request.Replaces, request.Office, request.Networks, request.NetworksActive, hostIds, request.SavedBy);
            printer = existing;

            // A PC taken off the list stops keeping the printer too, or "kept" would undo the removal for good. If it
            // is in the printer's office it is still served by network, and gets a fresh row at its next report.
            if (dropped.Count > 0)
            {
                _printers.RemoveStates((await _printers.GetStatesForPrinterAsync(printer.Id, cancellationToken)).Where(s => dropped.Contains(s.HostId)));
            }
        }

        printer.SetPrintDefaults(printDefaults);
        PrinterRules.Sign(printer, package, _signing);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return await _sender.Send(new GetPrintersQuery(), cancellationToken);
    }
}

public class DeletePrinterCommandHandler : IRequestHandler<DeletePrinterCommand, PrintersScreenDto>
{
    private readonly IPrinterRepository _printers;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ISender _sender;

    public DeletePrinterCommandHandler(IPrinterRepository printers, IUnitOfWork unitOfWork, ISender sender)
    {
        _printers = printers;
        _unitOfWork = unitOfWork;
        _sender = sender;
    }

    public async Task<PrintersScreenDto> Handle(DeletePrinterCommand request, CancellationToken cancellationToken)
    {
        var printer = await _printers.GetAsync(request.Id, cancellationToken)
            ?? throw new NotFoundException($"No printer with id '{request.Id}'.");

        _printers.RemoveStates(await _printers.GetStatesForPrinterAsync(printer.Id, cancellationToken));
        _printers.Remove(printer);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return await _sender.Send(new GetPrintersQuery(), cancellationToken);
    }
}

public class AddPrinterDriverPackageCommandHandler : IRequestHandler<AddPrinterDriverPackageCommand, PrintersScreenDto>
{
    private static readonly byte[] ZipMagic = [0x50, 0x4B, 0x03, 0x04];

    private readonly IPrinterRepository _printers;
    private readonly IAgentPackageStorage _storage;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ISender _sender;

    public AddPrinterDriverPackageCommandHandler(IPrinterRepository printers, IAgentPackageStorage storage, IUnitOfWork unitOfWork, ISender sender)
    {
        _printers = printers;
        _storage = storage;
        _unitOfWork = unitOfWork;
        _sender = sender;
    }

    public async Task<PrintersScreenDto> Handle(AddPrinterDriverPackageCommand request, CancellationToken cancellationToken)
    {
        var content = request.Content;
        if (!content.CanSeek)
        {
            throw new InvalidOperationException("A driver package upload must be seekable.");
        }

        if (content.Length is <= 0 or > PrinterDriverPackage.MaxBytes)
        {
            throw new DomainException($"A driver package is at most {PrinterDriverPackage.MaxBytes / 1000 / 1000} MB.");
        }

        var head = new byte[ZipMagic.Length];
        content.Position = 0;
        if (await content.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, cancellationToken) < head.Length || !head.AsSpan().SequenceEqual(ZipMagic))
        {
            throw new DomainException("A driver package must be a .zip file of the driver's folder, with its INF inside.");
        }

        content.Position = 0;
        var sha256 = Convert.ToHexString(await SHA256.HashDataAsync(content, cancellationToken)).ToLowerInvariant();
        var package = PrinterDriverPackage.Create(request.FileName, sha256, content.Length, request.UploadedBy);

        if (await _printers.FindPackageBySha256Async(sha256, cancellationToken) is { } same)
        {
            throw new ConflictException($"This package is already in the library as '{same.FileName}'.");
        }

        if ((await _printers.GetPackagesAsync(cancellationToken)).FirstOrDefault(p => p.FileName.Equals(package.FileName, StringComparison.OrdinalIgnoreCase)) is { } named)
        {
            throw new ConflictException($"There is already a package called '{named.FileName}'. Rename the file to add a different one.");
        }

        content.Position = 0;
        var (size, stored) = await _storage.SaveAsync(PrinterDriverStorage.Directory, package.StorageName, content, cancellationToken);
        if (size != package.SizeBytes || stored != sha256)
        {
            _storage.Delete(PrinterDriverStorage.Directory, package.StorageName);
            throw new InvalidOperationException("The driver package changed while it was being stored.");
        }

        await _printers.AddPackageAsync(package, cancellationToken);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return await _sender.Send(new GetPrintersQuery(), cancellationToken);
    }
}

public class DeletePrinterDriverPackageCommandHandler : IRequestHandler<DeletePrinterDriverPackageCommand, PrintersScreenDto>
{
    private readonly IPrinterRepository _printers;
    private readonly IAgentPackageStorage _storage;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ISender _sender;

    public DeletePrinterDriverPackageCommandHandler(IPrinterRepository printers, IAgentPackageStorage storage, IUnitOfWork unitOfWork, ISender sender)
    {
        _printers = printers;
        _storage = storage;
        _unitOfWork = unitOfWork;
        _sender = sender;
    }

    public async Task<PrintersScreenDto> Handle(DeletePrinterDriverPackageCommand request, CancellationToken cancellationToken)
    {
        var package = await _printers.GetPackageAsync(request.Id, cancellationToken)
            ?? throw new NotFoundException($"No driver package with id '{request.Id}'.");

        var users = (await _printers.GetAllAsync(cancellationToken)).Where(p => p.DriverPackageId == package.Id).Select(p => p.Name).ToList();
        if (users.Count > 0)
        {
            throw new ConflictException($"'{package.FileName}' is used by {string.Join(", ", users)}. Point them at another package first.");
        }

        _printers.RemovePackage(package);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        _storage.Delete(PrinterDriverStorage.Directory, package.StorageName);
        return await _sender.Send(new GetPrintersQuery(), cancellationToken);
    }
}
