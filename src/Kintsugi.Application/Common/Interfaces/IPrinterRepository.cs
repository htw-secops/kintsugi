using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

/// <summary>Printers, their driver packages and what each Windows agent last reported about them.</summary>
public interface IPrinterRepository
{
    Task<IReadOnlyList<Printer>> GetAllAsync(CancellationToken cancellationToken);

    Task<Printer?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The printer with this queue name, ignoring case: Windows treats queue names that way.</summary>
    Task<Printer?> FindByNameAsync(string name, CancellationToken cancellationToken);

    Task AddAsync(Printer printer, CancellationToken cancellationToken);

    void Remove(Printer printer);

    Task<IReadOnlyList<PrinterDriverPackage>> GetPackagesAsync(CancellationToken cancellationToken);

    Task<PrinterDriverPackage?> GetPackageAsync(Guid id, CancellationToken cancellationToken);

    Task<PrinterDriverPackage?> FindPackageBySha256Async(string sha256, CancellationToken cancellationToken);

    Task AddPackageAsync(PrinterDriverPackage package, CancellationToken cancellationToken);

    void RemovePackage(PrinterDriverPackage package);

    Task<IReadOnlyList<HostPrinterState>> GetStatesAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<HostPrinterState>> GetStatesForHostAsync(Guid hostId, CancellationToken cancellationToken);

    Task<IReadOnlyList<HostPrinterState>> GetStatesForPrinterAsync(Guid printerId, CancellationToken cancellationToken);

    Task AddStateAsync(HostPrinterState state, CancellationToken cancellationToken);

    void RemoveStates(IEnumerable<HostPrinterState> states);

    /// <summary>The one PrinterSettings row, or null before anyone has saved the office addresses.</summary>
    Task<PrinterSettings?> GetSettingsAsync(CancellationToken cancellationToken);

    Task AddSettingsAsync(PrinterSettings settings, CancellationToken cancellationToken);
}
