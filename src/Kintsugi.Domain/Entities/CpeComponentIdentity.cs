using Kintsugi.Domain.Enums;

namespace Kintsugi.Domain.Entities;

/// <summary>A separately installed component has its own version. The presence of its
/// parent in the CPE dictionary doesn't make the component's version a parent version.
/// Match only known conflicting pairs so a component-specific mapping remains possible.</summary>
public static class CpeComponentIdentity
{
    public const string ReviewReason =
        "This installation is a separate component. Choose its own product entry before assessing it.";

    private static readonly (string Vendor, string Product, string[] Subjects)[] Conflicts =
    [
        ("mozilla", "firefox", ["mozilla maintenance service"]),
        ("microsoft", "edge_chromium", ["microsoft edge update", "microsoft edge webview2 runtime"]),
        ("microsoft", "teams", ["microsoft teams meeting add-in for microsoft office", "teams machine-wide installer",
            "download microsoft teams desktop and mobile apps | microsoft teams"]),
        ("microsoft", "sql_server", ["microsoft sql server 2012 native client", "microsoft sql server vss writer",
            "microsoft sql server setup support files (english)", "microsoft system clr types for sql server 2019"]),
        ("microsoft", "office", ["microsoft.microsoftofficehub"]),
        ("adobe", "acrobat", ["acrobatnotificationclient"])
    ];

    public static bool IsConflict(CpeSubjectKind kind, string subject, string? vendor, string? product)
    {
        if (kind != CpeSubjectKind.Application || vendor == null || product == null) return false;
        var key = CpeMapping.Normalize(subject);
        var v = CpeMapping.Normalize(vendor);
        var p = CpeMapping.Normalize(product);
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
        return mappings;
    }
}
