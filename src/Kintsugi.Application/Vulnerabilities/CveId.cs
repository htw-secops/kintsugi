using System.Text.RegularExpressions;

namespace Kintsugi.Application.Vulnerabilities;

/// <summary>The shape of a CVE id on a route: <c>CVE-2024-9392</c>, any case.</summary>
internal static partial class CveId
{
    [GeneratedRegex(@"^CVE-\d{4}-\d{4,}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    internal static bool IsValid(string? id) => id is not null && Pattern().IsMatch(id.Trim());
}
