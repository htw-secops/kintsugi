using System.Text.RegularExpressions;

namespace Kintsugi.Application.MakerBios;

/// <summary>
/// What a maker BIOS package may be, and the text its signature covers. The Windows agent rebuilds
/// <see cref="CanonicalText"/> byte for byte (<c>maker_bios::canonical_text</c>), and a test on each side pins the same
/// vector, so a change here alone makes every agent refuse every package. See "Maker BIOS updates" in <c>src/CLAUDE.md</c>.
/// </summary>
public static class MakerBiosRules
{
    /// <summary>
    /// HP's own hosts: the reference catalog and the SoftPaqs it names. Only these are fetched, over https, and a redirect
    /// is followed only to another of them: the address comes from HP's catalog, and a server that fetched any address
    /// a catalog named could be pointed at its own metadata service.
    /// </summary>
    public static readonly IReadOnlySet<string> AllowedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "ftp.hp.com",
        "ftp.ext.hp.com",
        "hpia.hpcloud.hp.com",
    };

    /// <summary>How long a release must have been out before Kintsugi installs it: makers pull a bad BIOS within days
    /// (Shane, 2 Dec 2026, chose this over an administrator approving each model and version).</summary>
    public static readonly TimeSpan Soak = TimeSpan.FromDays(14);

    /// <summary>An HP BIOS SoftPaq is about 33 MB; anything far bigger is not one.</summary>
    public const long MaxBytes = 64L * 1024 * 1024;

    private static readonly Regex BoardPattern = new("^[A-Z0-9]{2,8}$", RegexOptions.CultureInvariant);
    private static readonly Regex VersionPattern = new(@"^\d{1,4}(\.\d{1,4}){1,3}$", RegexOptions.CultureInvariant);
    private static readonly Regex Sha256Pattern = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);

    public static string CanonicalText(string maker, string board, string version, string sha256) =>
        $"kintsugi-maker-bios-v1\n{maker}\n{board}\n{version}\n{sha256}";

    /// <summary>The file a package is kept and served under: a bare name, so it can be joined onto the folder.</summary>
    public static string FileName(string maker, string board, string version, string sha256) =>
        $"{maker.ToLowerInvariant()}-{board}-{version}-{sha256[..12]}.exe";

    /// <summary>Whether the catalog's board, version and hash are plain enough to go into a file name and a signed text.</summary>
    public static bool IsWellFormed(string board, string version, string sha256) =>
        BoardPattern.IsMatch(board) && VersionPattern.IsMatch(version) && Sha256Pattern.IsMatch(sha256);

    /// <summary>https, the default port, no user information, and one of <see cref="AllowedHosts"/>.</summary>
    public static bool IsAllowed(Uri url) =>
        url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort && string.IsNullOrEmpty(url.UserInfo) && AllowedHosts.Contains(url.Host);
}
