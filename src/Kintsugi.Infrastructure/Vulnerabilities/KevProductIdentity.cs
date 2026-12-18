using System.Text.RegularExpressions;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Infrastructure.Vulnerabilities;

/// <summary>Reporting identities only. These aliases cannot confirm mappings or authorise updates.
/// Reject unresolved reviewer resets, arbitrary prefixes, channels and lookalike product names.</summary>
public static partial class KevProductIdentity
{
    [GeneratedRegex(@"\Amozilla firefox \((?:x64|x86|arm64) [a-z]{2,3}(?:-[a-z]{2,4})?\)\z", RegexOptions.CultureInvariant)]
    private static partial Regex LocalisedFirefox();

    [GeneratedRegex(@"\Amozilla firefox esr(?: \((?:x64|x86|arm64) [a-z]{2,3}(?:-[a-z]{2,4})?\))?\z", RegexOptions.CultureInvariant)]
    private static partial Regex FirefoxEsr();

    [GeneratedRegex(@"\A7-zip(?: ([0-9]{1,3}\.[0-9]{2}))?(?: \((?:x64|x86|arm64)\))?\z", RegexOptions.CultureInvariant)]
    private static partial Regex SevenZip();

    [GeneratedRegex(@"\Awinrar(?: ([0-9]{1,3}\.[0-9]{2}))?(?: \((?:64|32)-bit\))?\z", RegexOptions.CultureInvariant)]
    private static partial Regex WinRar();

    [GeneratedRegex(@"\A[0-9]{1,3}\.[0-9]{1,2}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ArchiveVersion();

    [GeneratedRegex(@"\Amicrosoft visual c\+\+ (2005|2008|2010|2012|2013|2015(?:-(?:2019|2022))?|2017|2019|2022|v14)" +
        @" (?: ?(?<arch>x86|x64|arm64) )?redistributable(?: \((?<arch>x86|x64|arm64)\))?" +
        @"(?: - (?:(?<arch>x86|x64|arm64)|(?:(?<arch>x86|x64|arm64) )?(?<build>[0-9]+(?:\.[0-9]+){2,3})))?\z", RegexOptions.CultureInvariant)]
    private static partial Regex VisualRuntime();

    // A confirmed compiler/mobile mapping can predate the component checks. Derive an
    // independent reporting identity only for a fresh Windows inventory. Never change the
    // stored mapping or use its patch authority, prior positive results or exclusions.
    public static KevProduct? WindowsComponent(string subject, string version)
    {
        if (CpeComponentIdentity.IsZoomDesktop(subject) && CpeComponentIdentity.IsZoomRelease(version))
            return new("a", "zoom", "workplace_desktop");
        if (!subject.StartsWith("microsoft visual c++ ", StringComparison.Ordinal)) return null;
        var runtime = VisualRuntime().Match(subject);
        if (!runtime.Success || runtime.Groups["arch"].Captures.Count > 1) return null;
        // MSI commonly appends a zero revision to the three-part display version.
        // Never discard a nonzero fourth component or prefer a stale uninstall title.
        if (runtime.Groups["build"] is { Success: true, Value: var titleVersion } && titleVersion != version &&
            titleVersion + ".0" != version && titleVersion != version + ".0") return null;
        var major = runtime.Groups[1].Value switch
        {
            "2005" => "8", "2008" => "9", "2010" => "10", "2012" => "11", "2013" => "12", _ => "14"
        };
        return version.StartsWith(major + ".", StringComparison.Ordinal) && version.Count(c => c == '.') is 2 or 3 &&
            version.Split('.').All(p => uint.TryParse(p, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out _))
            ? new("a", "microsoft", "visual_c++_redistributable") : null;
    }

    public static KevProduct? Resolve(CpeSubjectKind kind, string subject, CpeMapping? mapping, string? version = null)
    {
        if (mapping is { ReconfirmationPending: true } or { Status: CpeMappingStatus.NotApplicable }) return null;
        if (mapping is { Status: CpeMappingStatus.Confirmed, IsAssessable: false }) return null;
        if (mapping is { IsAssessable: true })
        {
            var edition = kind != CpeSubjectKind.Application ? null : (mapping.Vendor, mapping.Product) switch
            {
                ("mozilla", "firefox") when FirefoxEsr().IsMatch(subject) => "esr",
                ("google", "earth") when subject == "google earth pro" => "pro",
                _ => null
            };
            return new(mapping.Part, mapping.Vendor!, mapping.Product!, edition);
        }
        if (kind == CpeSubjectKind.OperatingSystem)
            return subject == "macos" ? new("o", "apple", "macos") : null;

        // A version embedded in the title must agree with the independently reported
        // version. Installers, language packs and lookalike prefixes are not aliases.
        // The Windows agent strips a matching version out of DisplayName. Keep
        // the minor version numeric, including a stripped leading zero (24.09 to 24.9).
        if (version != null && ArchiveVersion().IsMatch(version))
        {
            if (SevenZip().Match(subject) is { Success: true } seven && (!seven.Groups[1].Success || seven.Groups[1].Value == version))
                return new("a", "7-zip", "7-zip");
            if (WinRar().Match(subject) is { Success: true } rar && (!rar.Groups[1].Success || rar.Groups[1].Value == version))
                return new("a", "rarlab", "winrar");
        }
        return subject switch
        {
            "google chrome" => new("a", "google", "chrome"),
            "google earth pro" => new("a", "google", "earth", "pro"),
            "microsoft edge" => new("a", "microsoft", "edge_chromium"),
            "mozilla firefox" => new("a", "mozilla", "firefox"),
            "adobe acrobat (64-bit)" or "adobe acrobat" => new("a", "adobe", "acrobat"),
            "adobe acrobat reader" or "adobe acrobat reader dc" or "adobe acrobat reader mui" => new("a", "adobe", "acrobat_reader_dc"),
            _ when FirefoxEsr().IsMatch(subject) => new("a", "mozilla", "firefox", "esr"),
            _ when LocalisedFirefox().IsMatch(subject) => new("a", "mozilla", "firefox"),
            _ => null
        };
    }
}
