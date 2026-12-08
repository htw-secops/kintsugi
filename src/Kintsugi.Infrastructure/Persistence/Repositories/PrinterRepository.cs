using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class PrinterRepository : IPrinterRepository
{
    private readonly ApplicationDbContext _context;

    public PrinterRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<IReadOnlyList<Printer>> GetAllAsync(CancellationToken cancellationToken) =>
        await _context.Printers.OrderBy(p => p.Name).ToListAsync(cancellationToken);

    public Task<Printer?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        _context.Printers.FirstOrDefaultAsync(p => p.Id == id, cancellationToken);

    public Task<Printer?> FindByNameAsync(string name, CancellationToken cancellationToken) =>
        _context.Printers.FirstOrDefaultAsync(p => p.Name.ToLower() == name.ToLower(), cancellationToken);

    public async Task AddAsync(Printer printer, CancellationToken cancellationToken) =>
        await _context.Printers.AddAsync(printer, cancellationToken);

    public void Remove(Printer printer) => _context.Printers.Remove(printer);

    public async Task<IReadOnlyList<PrinterDriverPackage>> GetPackagesAsync(CancellationToken cancellationToken) =>
        await _context.PrinterDriverPackages.OrderBy(p => p.FileName).ToListAsync(cancellationToken);

    public Task<PrinterDriverPackage?> GetPackageAsync(Guid id, CancellationToken cancellationToken) =>
        _context.PrinterDriverPackages.FirstOrDefaultAsync(p => p.Id == id, cancellationToken);

    public Task<PrinterDriverPackage?> FindPackageBySha256Async(string sha256, CancellationToken cancellationToken) =>
        _context.PrinterDriverPackages.FirstOrDefaultAsync(p => p.Sha256 == sha256, cancellationToken);

    public async Task AddPackageAsync(PrinterDriverPackage package, CancellationToken cancellationToken) =>
        await _context.PrinterDriverPackages.AddAsync(package, cancellationToken);

    public void RemovePackage(PrinterDriverPackage package) => _context.PrinterDriverPackages.Remove(package);

    public async Task<IReadOnlyList<HostPrinterState>> GetStatesAsync(CancellationToken cancellationToken) =>
        await _context.HostPrinterStates.ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<HostPrinterState>> GetStatesForHostAsync(Guid hostId, CancellationToken cancellationToken) =>
        await _context.HostPrinterStates.Where(s => s.HostId == hostId).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<HostPrinterState>> GetStatesForPrinterAsync(Guid printerId, CancellationToken cancellationToken) =>
        await _context.HostPrinterStates.Where(s => s.PrinterId == printerId).ToListAsync(cancellationToken);

    public async Task AddStateAsync(HostPrinterState state, CancellationToken cancellationToken) =>
        await _context.HostPrinterStates.AddAsync(state, cancellationToken);

    public void RemoveStates(IEnumerable<HostPrinterState> states) => _context.HostPrinterStates.RemoveRange(states);

    public Task<PrinterSettings?> GetSettingsAsync(CancellationToken cancellationToken) =>
        _context.PrinterSettings.FirstOrDefaultAsync(cancellationToken);

    public async Task AddSettingsAsync(PrinterSettings settings, CancellationToken cancellationToken) =>
        await _context.PrinterSettings.AddAsync(settings, cancellationToken);
}
