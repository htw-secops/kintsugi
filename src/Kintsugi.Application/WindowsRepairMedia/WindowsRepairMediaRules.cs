using System.Text.RegularExpressions;

namespace Kintsugi.Application.WindowsRepairMedia;

/// <summary>
/// What a Windows repair medium request may say, and the text its signature covers. The Windows agent rebuilds
/// <see cref="CanonicalText"/> byte for byte (<c>repair_install::canonical_text</c>), and a test on each side pins the
/// same vector, so a change here alone makes every agent refuse every medium.
/// </summary>
public static class WindowsRepairMediaRules
{
    /// <summary>
    /// Where Microsoft serves the Windows 11 ISO from microsoft.com/software-download/windows11. Only these hosts are
    /// fetched, over https, and a redirect is followed only to another of them: the link is pasted by an administrator,
    /// but a server that fetched any address it was given could be pointed at its own metadata service.
    /// </summary>
    public static readonly IReadOnlySet<string> AllowedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "software.download.prss.microsoft.com",
        "software-static.download.prss.microsoft.com",
    };

    /// <summary>Windows 11's first build is 22000; anything below is not a Windows 11 ISO.</summary>
    public const int MinBuild = 22000;
    public const int MaxBuild = 99999;

    private static readonly Regex Sha256Pattern = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);

    /// <summary>A language tag as Windows reports its installed language (<c>en-GB</c>, <c>en-US</c>, <c>pt-BR</c>).</summary>
    private static readonly Regex LanguagePattern = new("^[a-z]{2,3}-[A-Z]{2}$", RegexOptions.CultureInvariant);

    public static string CanonicalText(string sha256, int build, string language) =>
        $"kintsugi-windows-media-v1\n{sha256}\n{build}\n{language}";

    /// <summary>The file a medium is kept and served under: a bare name, so it can be joined onto the media folder.</summary>
    public static string FileName(string sha256, int build, string language) => $"windows-{build}-{language}-{sha256[..12]}.iso";

    /// <summary>The request in the form it is stored and signed in, or an <see cref="ArgumentException"/> naming what is wrong.</summary>
    public static (Uri Url, string Sha256, int Build, string Language) Normalise(string downloadUrl, string sha256, int build, string language)
    {
        if (!Uri.TryCreate(downloadUrl?.Trim(), UriKind.Absolute, out var url) || !IsAllowed(url))
        {
            throw new ArgumentException(
                "The download link must be an https link from Microsoft's Windows 11 download page (" + string.Join(" or ", AllowedHosts) + ").",
                nameof(downloadUrl));
        }

        var hash = (sha256 ?? "").Trim().ToLowerInvariant();
        if (!Sha256Pattern.IsMatch(hash))
        {
            throw new ArgumentException("The SHA-256 must be the 64 hexadecimal characters Microsoft lists under \"Verify your download\".", nameof(sha256));
        }

        if (build is < MinBuild or > MaxBuild)
        {
            throw new ArgumentException($"The build must be a Windows 11 build number, {MinBuild} to {MaxBuild} (26100 is 24H2).", nameof(build));
        }

        var tag = (language ?? "").Trim();
        if (!LanguagePattern.IsMatch(tag))
        {
            throw new ArgumentException("The language must be a tag such as en-GB (English International) or en-US (English).", nameof(language));
        }

        return (url, hash, build, tag);
    }

    /// <summary>https, the default port, no user information, and one of <see cref="AllowedHosts"/>.</summary>
    public static bool IsAllowed(Uri url) =>
        url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort && string.IsNullOrEmpty(url.UserInfo) && AllowedHosts.Contains(url.Host);
}
