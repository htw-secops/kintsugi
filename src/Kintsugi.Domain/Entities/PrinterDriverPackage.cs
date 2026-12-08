using System.Text.RegularExpressions;
using Kintsugi.Domain.Common;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// A printer driver as an administrator uploaded it: a zip of the maker's driver folder (the INF and everything beside
/// it), which the Windows agent downloads, checks against <see cref="Sha256"/>, unpacks and adds with <c>pnputil</c>. One
/// package can hold several Windows drivers (a Fujifilm package covers a family of models), so the driver a printer uses
/// is named on the <see cref="Printer"/>, and the package's hash is part of that printer's signed text.
/// </summary>
/// <remarks>
/// Kept at <c>&lt;AgentPackages:Directory&gt;/printer-drivers/&lt;sha256&gt;.zip</c> and served to a fleet certificate only
/// (<c>/api/agent-packages/printer-drivers/&lt;sha256&gt;</c>). Immutable: a newer driver is a new package, and the
/// printers that should use it are pointed at it, which re-signs them. Deleting one is refused while a printer uses it.
/// </remarks>
public class PrinterDriverPackage : BaseEntity
{
    public const int MaxFileNameLength = 128;

    /// <summary>The largest package accepted: nginx's own request ceiling (<c>client_max_body_size 200m</c>).</summary>
    public const long MaxBytes = 200L * 1000 * 1000;

    private static readonly Regex Sha256Pattern = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);

    /// <summary>The name it was uploaded under ("ff-k543p-pcl6.zip"): what the screen shows and what the NinjaOne import
    /// matches <c>driver_package</c> against. Never used as a path.</summary>
    public string FileName { get; private set; } = default!;

    /// <summary>Lowercase hex, computed by the server as it stored the upload.</summary>
    public string Sha256 { get; private set; } = default!;

    public long SizeBytes { get; private set; }

    public string? UploadedBy { get; private set; }

    private PrinterDriverPackage()
    {
    }

    public static PrinterDriverPackage Create(string fileName, string sha256, long sizeBytes, string? uploadedBy)
    {
        fileName = Path.GetFileName((fileName ?? string.Empty).Trim());
        if (fileName.Length is 0 or > MaxFileNameLength || fileName.Any(char.IsControl)
            || !fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            throw new DomainException($"A driver package is a .zip file whose name is at most {MaxFileNameLength} characters.");
        }

        if (!Sha256Pattern.IsMatch(sha256))
        {
            throw new DomainException("A driver package's SHA-256 is 64 lowercase hex digits.");
        }

        if (sizeBytes is <= 0 or > MaxBytes)
        {
            throw new DomainException($"A driver package is at most {MaxBytes / 1000 / 1000} MB.");
        }

        return new PrinterDriverPackage { FileName = fileName, Sha256 = sha256, SizeBytes = sizeBytes, UploadedBy = uploadedBy };
    }

    /// <summary>The bare file name it is stored under, inside the printer-drivers folder.</summary>
    public string StorageName => $"{Sha256}.zip";
}
