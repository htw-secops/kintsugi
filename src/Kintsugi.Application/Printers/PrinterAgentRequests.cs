using FluentValidation;
using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Printers;

// The Windows agent's half (printers.rs): fetch this PC's printers at the hourly check-in, then report what it did.
// Both carry the serial number, which [RequireAgentIdentity] compares with the certificate nginx verified.

/// <summary><c>GET /api/printers</c>: the signed printers this PC gets and the one to make its default.</summary>
public record GetAgentPrintersQuery(string SerialNumber) : IRequest<AgentPrintersDto>, IAgentScopedRequest;

/// <summary><c>POST /api/printer-results</c>: one result per printer the agent was served, sent even when there are none, so
/// rows for printers the PC no longer gets are cleared.</summary>
public record ReportPrinterResultsCommand(string SerialNumber, IReadOnlyList<PrinterResultInput> Results) : IRequest, IAgentScopedRequest;

/// <param name="State">A <see cref="PrinterInstallState"/> member name.</param>
public record PrinterResultInput(Guid PrinterId, string State, string? Detail);

/// <summary>One driver package's bytes, for <c>/api/agent-packages/printer-drivers/&lt;sha256&gt;</c>; null for a hash
/// the library does not hold.</summary>
public record GetPrinterDriverPackageFileQuery(string Sha256) : IRequest<Stream?>;

public class ReportPrinterResultsCommandValidator : AbstractValidator<ReportPrinterResultsCommand>
{
    public const int MaxResults = 200;

    /// <summary>Generous on purpose: a longer detail is cut to <see cref="HostPrinterState.MaxDetailLength"/> when stored,
    /// rather than costing the whole report a 400.</summary>
    public const int MaxDetailLength = 8000;

    public ReportPrinterResultsCommandValidator()
    {
        RuleFor(c => c.SerialNumber).NotEmpty().MaximumLength(255);
        RuleFor(c => c.Results).NotNull().Must(r => r is null || r.Count <= MaxResults)
            .WithMessage($"At most {MaxResults} printer results in one report.");
        RuleForEach(c => c.Results).ChildRules(r =>
        {
            r.RuleFor(x => x.State).NotEmpty().Must(s => Enum.TryParse<PrinterInstallState>(s, ignoreCase: false, out var v) && Enum.IsDefined(v))
                .WithMessage("State must be Installed or Failed.");
            r.RuleFor(x => x.Detail).MaximumLength(MaxDetailLength);
        });
    }
}

public class GetAgentPrintersQueryHandler : IRequestHandler<GetAgentPrintersQuery, AgentPrintersDto>
{
    private readonly IPrinterRepository _printers;
    private readonly IHostRepository _hosts;

    public GetAgentPrintersQueryHandler(IPrinterRepository printers, IHostRepository hosts)
    {
        _printers = printers;
        _hosts = hosts;
    }

    public async Task<AgentPrintersDto> Handle(GetAgentPrintersQuery request, CancellationToken cancellationToken)
    {
        // Nothing rather than a 404, as for baselines: an enrolled host that has not registered yet simply has no printers.
        var host = await _hosts.GetBySerialNumberAsync(request.SerialNumber, cancellationToken);
        if (host is null)
        {
            return new AgentPrintersDto([], null);
        }

        var served = PrinterAssignment.ServedTo(
            host, await _printers.GetAllAsync(cancellationToken), await _printers.GetStatesForHostAsync(host.Id, cancellationToken),
            await _printers.GetSettingsAsync(cancellationToken));
        var packages = (await _printers.GetPackagesAsync(cancellationToken)).ToDictionary(p => p.Id);

        var printers = served
            .Where(s => packages.ContainsKey(s.Printer.DriverPackageId))
            .Select(s =>
            {
                var p = s.Printer;
                var package = packages[p.DriverPackageId];
                return new AgentPrinterDto(
                    p.Id, p.Name, p.Address, p.DriverName, package.Sha256, package.SizeBytes, p.Color, p.Duplex, p.Paper, p.SecurePrint,
                    p.Replaces, p.Signature!, p.PrintDefaults, p.PrintDefaultsSignature);
            })
            .ToList();

        var defaultPrinter = PrinterAssignment.DefaultOf(served)?.Name;
        return new AgentPrintersDto(printers, printers.Any(p => p.Name == defaultPrinter) ? defaultPrinter : null);
    }
}

public class ReportPrinterResultsCommandHandler : IRequestHandler<ReportPrinterResultsCommand>
{
    private readonly IPrinterRepository _printers;
    private readonly IHostRepository _hosts;
    private readonly IUnitOfWork _unitOfWork;

    public ReportPrinterResultsCommandHandler(IPrinterRepository printers, IHostRepository hosts, IUnitOfWork unitOfWork)
    {
        _printers = printers;
        _hosts = hosts;
        _unitOfWork = unitOfWork;
    }

    public async Task Handle(ReportPrinterResultsCommand request, CancellationToken cancellationToken)
    {
        var host = await _hosts.GetBySerialNumberAsync(request.SerialNumber, cancellationToken);
        if (host is null)
        {
            return;
        }

        var states = await _printers.GetStatesForHostAsync(host.Id, cancellationToken);
        var served = PrinterAssignment.ServedTo(
                host, await _printers.GetAllAsync(cancellationToken), states, await _printers.GetSettingsAsync(cancellationToken))
            .Select(s => s.Printer.Id).ToHashSet();
        var now = DateTimeOffset.UtcNow;

        // Only for printers this PC is served now: anything else would let an agent record a printer onto itself, and
        // through "kept" be served it from then on.
        foreach (var result in request.Results.Where(r => served.Contains(r.PrinterId)).GroupBy(r => r.PrinterId).Select(g => g.Last()))
        {
            var state = Enum.Parse<PrinterInstallState>(result.State);
            if (states.FirstOrDefault(s => s.PrinterId == result.PrinterId) is { } row)
            {
                row.Update(state, result.Detail, now);
            }
            else
            {
                await _printers.AddStateAsync(HostPrinterState.Record(host.Id, result.PrinterId, state, result.Detail, now), cancellationToken);
            }
        }

        // A printer this PC is no longer served has been removed by the agent (it removes any queue it manages and was not
        // served), so its row goes, and with it "kept".
        _printers.RemoveStates(states.Where(s => !served.Contains(s.PrinterId)));
        await _unitOfWork.SaveChangesAsync(cancellationToken);
    }
}

public class GetPrinterDriverPackageFileQueryHandler : IRequestHandler<GetPrinterDriverPackageFileQuery, Stream?>
{
    private readonly IPrinterRepository _printers;
    private readonly IAgentPackageStorage _storage;

    public GetPrinterDriverPackageFileQueryHandler(IPrinterRepository printers, IAgentPackageStorage storage)
    {
        _printers = printers;
        _storage = storage;
    }

    public async Task<Stream?> Handle(GetPrinterDriverPackageFileQuery request, CancellationToken cancellationToken)
    {
        // The lookup is by exact hash, so the route never opens a name it was handed.
        var package = await _printers.FindPackageBySha256Async(request.Sha256.ToLowerInvariant(), cancellationToken);
        return package is null ? null : _storage.OpenRead(PrinterDriverStorage.Directory, package.StorageName);
    }
}
