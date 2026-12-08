using System.Text.Json;
using FluentValidation;
using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Application.Printers;

/// <summary>
/// Brings in the NinjaOne printer script's <c>printer-config.json</c>, the one-off move from that script to Kintsugi. Each
/// printer arrives with its office network but with networks <em>off</em>, so it reaches no PC but the ones in
/// <paramref name="HostNames"/> until an administrator switches its office on. A printer whose name is already taken, whose
/// driver package is not in the library yet, or that the rules refuse is skipped with the reason, never half-imported.
/// </summary>
/// <param name="DryRun">Say what would happen and save nothing: the screen shows this before the real import.</param>
public record ImportPrintersCommand(string Json, IReadOnlyList<string> HostNames, bool DryRun, string? ImportedBy) : IRequest<PrinterImportDto>;

public class ImportPrintersCommandValidator : AbstractValidator<ImportPrintersCommand>
{
    public const int MaxJsonLength = 1_000_000;

    public ImportPrintersCommandValidator()
    {
        RuleFor(c => c.Json).NotEmpty().MaximumLength(MaxJsonLength);
        RuleFor(c => c.HostNames).NotNull().Must(h => h is null || h.Count <= 50).WithMessage("Name at most 50 test PCs.");
    }
}

public class ImportPrintersCommandHandler : IRequestHandler<ImportPrintersCommand, PrinterImportDto>
{
    private readonly IPrinterRepository _printers;
    private readonly IHostRepository _hosts;
    private readonly IArtifactSigningService _signing;
    private readonly IUnitOfWork _unitOfWork;

    public ImportPrintersCommandHandler(IPrinterRepository printers, IHostRepository hosts, IArtifactSigningService signing, IUnitOfWork unitOfWork)
    {
        _printers = printers;
        _hosts = hosts;
        _signing = signing;
        _unitOfWork = unitOfWork;
    }

    public async Task<PrinterImportDto> Handle(ImportPrintersCommand request, CancellationToken cancellationToken)
    {
        JsonElement root;
        try
        {
            root = JsonDocument.Parse(request.Json).RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new DomainException($"That is not a JSON file: {ex.Message}");
        }

        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("printers", out var listed) || listed.ValueKind != JsonValueKind.Array)
        {
            throw new DomainException("That is not the NinjaOne printer-config.json: it has no \"printers\" list.");
        }

        var hostIds = await PrinterRules.ResolveHostsAsync(_hosts, request.HostNames, cancellationToken);
        var packages = await _printers.GetPackagesAsync(cancellationToken);
        var taken = (await _printers.GetAllAsync(cancellationToken)).Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // unknown_subnet_printers are the same shape with no subnet: imported with no network, for a list to reach them.
        var entries = listed.EnumerateArray().ToList();
        if (root.TryGetProperty("unknown_subnet_printers", out var unknown) && unknown.ValueKind == JsonValueKind.Array)
        {
            entries.AddRange(unknown.EnumerateArray());
        }

        var rows = new List<PrinterImportRowDto>();
        foreach (var entry in entries.Where(e => e.ValueKind == JsonValueKind.Object))
        {
            var name = Text(entry, "printer_name") ?? "";
            var office = Text(entry, "office");
            var subnet = Text(entry, "subnet");
            var packageName = Text(entry, "driver_package") is { } path ? Path.GetFileName(path.Replace('\\', '/')) : null;
            string? skipped = null;
            try
            {
                var package = packages.FirstOrDefault(p => p.FileName.Equals(packageName, StringComparison.OrdinalIgnoreCase));
                if (string.IsNullOrWhiteSpace(name))
                {
                    skipped = "It has no printer_name.";
                }
                else if (!taken.Add(name.Trim()))
                {
                    skipped = "There is already a printer with this name.";
                }
                else if (Text(entry, "printer_ip") is not { } address)
                {
                    skipped = "It has no printer_ip (the NinjaOne script scanned for one); add it by hand.";
                }
                else if (package is null)
                {
                    skipped = packageName is null ? "It names no driver_package." : $"The driver package '{packageName}' is not in the library yet: upload it first.";
                }
                else
                {
                    var printer = Printer.Create(
                        name, address, package, Text(entry, "driver_name") ?? "", Color(entry), Duplex(entry), Text(entry, "default_paper") ?? "A4",
                        SecurePrint(entry), Replaces(entry), office, subnet is null ? [] : [subnet], networksActive: false, hostIds, request.ImportedBy);
                    PrinterRules.Sign(printer, package, _signing);
                    if (!request.DryRun)
                    {
                        await _printers.AddAsync(printer, cancellationToken);
                    }
                }
            }
            catch (DomainException ex)
            {
                skipped = ex.Message;
            }

            rows.Add(new PrinterImportRowDto(name, office, subnet, packageName, skipped));
        }

        if (!request.DryRun)
        {
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        return new PrinterImportDto(request.DryRun, rows);
    }

    private static string? Text(JsonElement entry, string property) =>
        entry.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!.Trim()
            : null;

    /// <summary>The NinjaOne script's own rule: colour unless <c>default_color</c> is missing, false or "Grayscale".</summary>
    private static bool Color(JsonElement entry) =>
        entry.TryGetProperty("default_color", out var value)
        && (value.ValueKind == JsonValueKind.True
            || (value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text && !text.Equals("Grayscale", StringComparison.OrdinalIgnoreCase)));

    private static PrinterDuplex Duplex(JsonElement entry) =>
        Text(entry, "default_duplex") is not { } text ? PrinterDuplex.TwoSidedLongEdge
        : Enum.TryParse<PrinterDuplex>(text, ignoreCase: true, out var duplex) && Enum.IsDefined(duplex) ? duplex
        : throw new DomainException($"'{text}' is not a duplex setting Kintsugi sets.");

    /// <summary>The NinjaOne script chose the registry value by <c>driver_family</c>; so does this.</summary>
    private static PrinterSecurePrint SecurePrint(JsonElement entry)
    {
        if (!entry.TryGetProperty("secure_print", out var value) || value.ValueKind != JsonValueKind.True)
        {
            return PrinterSecurePrint.None;
        }

        return Text(entry, "driver_family")?.ToLowerInvariant() switch
        {
            "canon" => PrinterSecurePrint.Canon,
            "fujifilm" or "xerox" or "fujixerox" => PrinterSecurePrint.Fujifilm,
            var family => throw new DomainException($"Secure print for '{family}' drivers is not something Kintsugi sets: add this printer by hand."),
        };
    }

    private static IEnumerable<string> Replaces(JsonElement entry) =>
        entry.TryGetProperty("replaces", out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToList()
            : [];
}
