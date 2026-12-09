using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Printers;

/// <summary>The Printers screen. Every admin command answers with it.</summary>
public record GetPrintersQuery : IRequest<PrintersScreenDto>;

/// <summary>The PCs one printer is served to, with what each last reported.</summary>
public record GetPrinterHostsQuery(Guid PrinterId) : IRequest<IReadOnlyList<PrinterHostDto>>;

/// <summary>The printers one PC gets: the host page's Printers panel.</summary>
public record GetHostPrintersQuery(Guid HostId) : IRequest<IReadOnlyList<HostPrinterDto>>;

public class GetPrintersQueryHandler : IRequestHandler<GetPrintersQuery, PrintersScreenDto>
{
    private readonly IPrinterRepository _printers;
    private readonly IHostRepository _hosts;

    public GetPrintersQueryHandler(IPrinterRepository printers, IHostRepository hosts)
    {
        _printers = printers;
        _hosts = hosts;
    }

    public async Task<PrintersScreenDto> Handle(GetPrintersQuery request, CancellationToken cancellationToken)
    {
        var printers = await _printers.GetAllAsync(cancellationToken);
        var packages = await _printers.GetPackagesAsync(cancellationToken);
        var states = await _printers.GetStatesAsync(cancellationToken);
        var settings = await _printers.GetSettingsAsync(cancellationToken);
        var hosts = await _hosts.GetAllAsync(cancellationToken);
        var names = hosts.ToDictionary(h => h.Id, h => h.Hostname);
        var stateOf = states.ToDictionary(s => (s.HostId, s.PrinterId));

        // Served is computed per PC, once, the way the agent's own fetch computes it.
        var appliesTo = new Dictionary<Guid, int>();
        var installed = new Dictionary<Guid, int>();
        var failed = new Dictionary<Guid, int>();
        foreach (var host in hosts)
        {
            foreach (var served in PrinterAssignment.ServedTo(host, printers, states, settings))
            {
                var id = served.Printer.Id;
                appliesTo[id] = appliesTo.GetValueOrDefault(id) + 1;
                if (stateOf.TryGetValue((host.Id, id), out var state))
                {
                    var tally = state.State == Domain.Enums.PrinterInstallState.Installed ? installed : failed;
                    tally[id] = tally.GetValueOrDefault(id) + 1;
                }
            }
        }

        var packageById = packages.ToDictionary(p => p.Id);
        return new PrintersScreenDto(
            printers.Select(p => new PrinterDto(
                    p.Id, p.Name, p.Address, p.DriverPackageId, packageById.TryGetValue(p.DriverPackageId, out var package) ? package.FileName : "",
                    p.DriverName, p.Color, p.Duplex, p.Paper, p.SecurePrint, p.Replaces, p.Office, p.Networks, p.NetworksActive,
                    p.AssignedHostIds.Where(names.ContainsKey).Select(id => names[id]).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList(),
                    appliesTo.GetValueOrDefault(p.Id), installed.GetValueOrDefault(p.Id), failed.GetValueOrDefault(p.Id),
                    p.CreatedAtUtc, p.UpdatedAtUtc, p.UpdatedBy ?? p.CreatedBy, p.PrintDefaults))
                .ToList(),
            packages.Select(k => new PrinterDriverPackageDto(
                    k.Id, k.FileName, k.Sha256, k.SizeBytes, k.UploadedBy, k.CreatedAtUtc, printers.Count(p => p.DriverPackageId == k.Id)))
                .ToList(),
            settings?.OfficePublicAddresses ?? []);
    }
}

public class GetPrinterHostsQueryHandler : IRequestHandler<GetPrinterHostsQuery, IReadOnlyList<PrinterHostDto>>
{
    private readonly IPrinterRepository _printers;
    private readonly IHostRepository _hosts;

    public GetPrinterHostsQueryHandler(IPrinterRepository printers, IHostRepository hosts)
    {
        _printers = printers;
        _hosts = hosts;
    }

    public async Task<IReadOnlyList<PrinterHostDto>> Handle(GetPrinterHostsQuery request, CancellationToken cancellationToken)
    {
        var printer = await _printers.GetAsync(request.PrinterId, cancellationToken)
            ?? throw new NotFoundException($"No printer with id '{request.PrinterId}'.");
        var states = await _printers.GetStatesForPrinterAsync(printer.Id, cancellationToken);
        var stateOf = states.ToDictionary(s => s.HostId);
        var settings = await _printers.GetSettingsAsync(cancellationToken);

        var rows = new List<PrinterHostDto>();
        foreach (var host in await _hosts.GetAllAsync(cancellationToken))
        {
            var served = PrinterAssignment.ServedTo(host, [printer], states, settings).SingleOrDefault();
            if (served is null)
            {
                continue;
            }

            stateOf.TryGetValue(host.Id, out var state);
            rows.Add(new PrinterHostDto(host.Id, host.Hostname, host.IpAddress, served.Match, state?.State, state?.Detail, state?.ReportedUtc));
        }

        return rows.OrderBy(r => r.Hostname, StringComparer.OrdinalIgnoreCase).ToList();
    }
}

public class GetHostPrintersQueryHandler : IRequestHandler<GetHostPrintersQuery, IReadOnlyList<HostPrinterDto>>
{
    private readonly IPrinterRepository _printers;
    private readonly IHostRepository _hosts;

    public GetHostPrintersQueryHandler(IPrinterRepository printers, IHostRepository hosts)
    {
        _printers = printers;
        _hosts = hosts;
    }

    public async Task<IReadOnlyList<HostPrinterDto>> Handle(GetHostPrintersQuery request, CancellationToken cancellationToken)
    {
        var host = await _hosts.GetByIdAsync(request.HostId, cancellationToken)
            ?? throw new NotFoundException($"No host with id '{request.HostId}'.");
        var states = await _printers.GetStatesForHostAsync(host.Id, cancellationToken);
        var served = PrinterAssignment.ServedTo(
            host, await _printers.GetAllAsync(cancellationToken), states, await _printers.GetSettingsAsync(cancellationToken));
        var defaultPrinter = PrinterAssignment.DefaultOf(served);
        var stateOf = states.ToDictionary(s => s.PrinterId);

        return served.Select(s =>
            {
                stateOf.TryGetValue(s.Printer.Id, out var state);
                return new HostPrinterDto(
                    s.Printer.Id, s.Printer.Name, s.Printer.Office, s.Match, s.Printer == defaultPrinter, state?.State, state?.Detail, state?.ReportedUtc);
            })
            .ToList();
    }
}
