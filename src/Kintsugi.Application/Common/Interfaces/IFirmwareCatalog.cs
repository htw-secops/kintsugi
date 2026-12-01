namespace Kintsugi.Application.Common.Interfaces;

/// <summary>
/// The newest BIOS a laptop's maker publishes for one board, read from the maker's own public catalog (HP, Lenovo, Dell).
/// See <c>Kintsugi.Infrastructure/Firmware/FirmwareCatalogClient.cs</c>.
/// </summary>
public interface IFirmwareCatalog
{
    /// <summary>Null when the maker is not one Kintsugi knows, the board is unknown to the maker, or the lookup failed:
    /// "could not tell", never "current". Never throws for a lookup that went wrong.</summary>
    Task<FirmwareRelease?> GetLatestBiosAsync(string? manufacturer, string? board, CancellationToken cancellationToken);
}

/// <param name="Source">The maker whose catalog answered: "HP", "Lenovo" or "Dell".</param>
public record FirmwareRelease(string Version, DateOnly? Released, string Source);
