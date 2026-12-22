using Kintsugi.Domain.Common;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// The installed packages that need one source package on one Linux host (IP-1341): the answer to "why can't this
/// vulnerable package just go?" (mozjs91 is needed by GNOME). Reported by the Linux agent from
/// <c>apt-cache rdepends --installed</c> for the source packages the server asked about, and replaced as a set each time
/// the host reports.
/// </summary>
/// <remarks>Package names only: nothing about a person or an address. Held for display beside a finding and never an
/// input to matching, scoring or anything an agent runs.</remarks>
public class HostPackageDependants : BaseEntity
{
    public const int MaxDependants = 50;

    public Guid HostId { get; private set; }

    /// <summary>The source package a finding names, as <see cref="InstalledPackage.Name"/> does.</summary>
    public string SourcePackage { get; private set; } = default!;

    /// <summary>Binary packages installed on the host that depend on it, at most <see cref="MaxDependants"/>.</summary>
    public string[] Dependants { get; private set; } = [];

    public DateTimeOffset ReportedAtUtc { get; private set; }

    private HostPackageDependants() { }

    public static HostPackageDependants Create(Guid hostId, string sourcePackage, IEnumerable<string> dependants, DateTimeOffset reportedAtUtc) =>
        new()
        {
            HostId = hostId,
            SourcePackage = sourcePackage,
            Dependants = dependants.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(MaxDependants).ToArray(),
            ReportedAtUtc = reportedAtUtc
        };
}
