using System.Text.RegularExpressions;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Domain.Entities;

/// <summary>A separately installed component has its own version. The presence of its
/// parent in the CPE dictionary doesn't make the component's version a parent version.
/// Match only known conflicting pairs so a component-specific mapping remains possible.</summary>
public static partial class CpeComponentIdentity
{
    public const string ReviewReason =
        "This installation is a different product or component. Choose its own product entry before assessing it.";

    private static readonly string[] ZoomDesktopNames = ["zoom workplace", "zoom workplace (64-bit)", "zoom workplace (32-bit)"];

    public static bool IsZoomDesktop(string subject) => ZoomDesktopNames.Contains(subject);

    [GeneratedRegex(@"\A([0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,5})(?: \([0-9]{1,10}\))?\z", RegexOptions.CultureInvariant)]
    private static partial Regex ZoomRelease();

    public static bool IsZoomRelease(string version) => ZoomRelease().IsMatch(version);

    /// <summary>Zoom's desktop CPE uses the release number. Keep the complete display
    /// version on the installation, its assessment, and any finding.</summary>
    public static string ReleaseVersion(string subject, string vendor, string product, string version) =>
        vendor == "zoom" && product == "workplace_desktop" && IsZoomDesktop(subject) &&
        ZoomRelease().Match(version) is { Success: true } match ? match.Groups[1].Value : version;

    private static readonly (string Vendor, string Product, string[] Subjects)[] Conflicts =
    [
        ("mozilla", "firefox", ["mozilla maintenance service"]),
        ("microsoft", "edge_chromium", ["microsoft edge update", "microsoft edge webview2 runtime"]),
        ("microsoft", "teams", ["microsoft teams meeting add-in for microsoft office", "teams machine-wide installer",
            "download microsoft teams desktop and mobile apps | microsoft teams"]),
        ("microsoft", "sql_server", ["microsoft sql server 2012 native client", "microsoft sql server vss writer",
            "microsoft sql server setup support files (english)", "microsoft system clr types for sql server 2019"]),
        ("microsoft", "office", ["microsoft.microsoftofficehub"]),
        ("microsoft", "visual_c++", ["vcredist140", "vcredist2015"]),
        // The workplace CPE names mobile apps. The desktop client has a separate CPE.
        ("zoom", "workplace", ZoomDesktopNames),
        ("adobe", "acrobat", ["acrobatnotificationclient"])
    ];

    public static bool IsConflict(CpeSubjectKind kind, string subject, string? vendor, string? product)
    {
        if (kind != CpeSubjectKind.Application || vendor == null || product == null) return false;
        var key = CpeMapping.Normalize(subject);
        var v = CpeMapping.Normalize(vendor);
        var p = CpeMapping.Normalize(product);
        // Redistributables use runtime build numbers. The compiler uses product years.
        // Truncated inventory titles can be set aside but must never establish an alias.
        if (v == "microsoft" && p == "visual_c++" && key.StartsWith("microsoft visual c++ ", StringComparison.Ordinal)
            && (key.Contains("redistrib", StringComparison.Ordinal) || key.EndsWith('…'))) return true;
        foreach (var rule in Conflicts)
            if (v == rule.Vendor && p == rule.Product && rule.Subjects.Contains(key)) return true;
        return false;
    }

    // Persisted keys and components are normalized on write. Apply the same rule inside
    // the query so a large stale match set never reaches reporting or the work queue.
    public static IQueryable<CpeMapping> WithoutComponentConflicts(this IQueryable<CpeMapping> mappings)
    {
        foreach (var (vendor, product, subjects) in Conflicts)
            mappings = mappings.Where(m => m.SubjectKind != CpeSubjectKind.Application ||
                m.Vendor != vendor || m.Product != product || !subjects.Contains(m.SubjectKey));
        return mappings.Where(m => m.SubjectKind != CpeSubjectKind.Application || m.Vendor != "microsoft"
            || m.Product != "visual_c++" || !m.SubjectKey.StartsWith("microsoft visual c++ ")
            || (!m.SubjectKey.Contains("redistrib") && !m.SubjectKey.EndsWith("…")));
    }
}
