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

    /// <summary>The maker's newest BIOS package for the board: where to download it, its SHA-256 and size. HP only (its
    /// reference catalog); null for anyone else, an unknown board or a failed lookup. Never throws for a lookup that went
    /// wrong.</summary>
    Task<FirmwarePackage?> GetBiosPackageAsync(string? manufacturer, string? board, CancellationToken cancellationToken);
}

/// <param name="Source">The maker whose catalog answered: "HP", "Lenovo" or "Dell".</param>
public record FirmwareRelease(string Version, DateOnly? Released, string Source);

/// <param name="Url">On one of <c>MakerBiosRules.AllowedHosts</c>, as the catalog gave it.</param>
/// <param name="Sha256">Lower-case hex, from the maker's catalog.</param>
/// <param name="Name">The maker's own name for the package (HP's SoftPaq number, <c>sp174391</c>).</param>
public record FirmwarePackage(string Maker, string Board, string Version, DateOnly? Released, string Url, string Sha256, long Size, string Name);
