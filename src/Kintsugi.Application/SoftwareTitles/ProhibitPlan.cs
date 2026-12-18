using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.SoftwareTitles;

/// <summary>
/// Works out, for one application name, what a one-click Prohibit would create on each OS (IP-1265): which
/// source removes it, how many hosts that reaches, and whether the script that would run is ready. The one
/// place for both the preview and the POST, so the dialog never promises what the POST does not do.
/// </summary>
/// <remarks>
/// Only end-user, non-removed hosts count, because the title it makes is an end-user title
/// (<see cref="HostRole.EndUserDevice"/>, the Create command's default) and acts on nothing else. Nothing here
/// writes or signs; the script state is read by running <see cref="SoftwareTitleScripts"/> on a transient
/// title that is never added to the context, so the screen's own rule decides it rather than a second copy.
/// </remarks>
public sealed class ProhibitPlan
{
    public const string PackageManagerSource = "packageManager";
    public const string CustomSource = "custom";

    private static readonly string[] OperatingSystems = [PlatformBucket.Windows, PlatformBucket.MacOs, PlatformBucket.Linux];

    private readonly ISoftwareTitleRepository _titles;
    private readonly IHostRepository _hosts;
    private readonly IInstalledApplicationRepository _installed;
    private readonly SoftwareTitleScripts _scripts;

    public ProhibitPlan(
        ISoftwareTitleRepository titles, IHostRepository hosts, IInstalledApplicationRepository installed, IUpgradePathRepository upgradePaths)
    {
        _titles = titles;
        _hosts = hosts;
        _installed = installed;
        _scripts = new SoftwareTitleScripts(upgradePaths);
    }

    /// <summary>The sentence for a name that must never be prohibited, or null. Kintsugi's own agent registers as
    /// "Kintsugi Patching Agent"; removing it would cut the PC off from the fleet.</summary>
    public static string? RefusalFor(string name)
    {
        if (name.StartsWith("Kintsugi", StringComparison.OrdinalIgnoreCase))
        {
            return "Kintsugi cannot remove itself.";
        }

        if (PackageManagerCatalog.TryGet(name, out var manager))
        {
            return $"{name} is a package manager; removing it would stop every application under {manager.Name} patching.";
        }

        return null;
    }

    public static string NoHostMessage(string name, string? operatingSystem = null) =>
        operatingSystem is null ? $"No PC has {name} installed." : $"No {operatingSystem} PC has {name} installed.";

    public async Task<ProhibitPreviewDto> BuildAsync(string applicationName, CancellationToken cancellationToken)
    {
        var name = applicationName.Trim();
        if (RefusalFor(name) is { } refusal)
        {
            return new ProhibitPreviewDto(name, refusal, Array.Empty<ProhibitOptionDto>());
        }

        var hosts = (await _hosts.GetAllAsync(cancellationToken))
            .Where(h => h.DeletedAtUtc is null && h.Role == HostRole.EndUserDevice)
            .ToDictionary(h => h.Id);
        var inventory = (await _installed.GetAllAsync(cancellationToken))
            .Where(a => hosts.ContainsKey(a.HostId))
            .GroupBy(a => a.HostId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var options = new List<ProhibitOptionDto>();
        foreach (var os in OperatingSystems)
        {
            var onOs = hosts.Values
                .Where(h => string.Equals(PlatformBucket.From(h.OperatingSystem), os, StringComparison.OrdinalIgnoreCase))
                .Select(h => (Host: h, Inventory: inventory.GetValueOrDefault(h.Id) ?? new List<InstalledApplication>()))
                .Where(x => x.Inventory.Any(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (onOs.Count == 0)
            {
                continue;
            }

            options.Add(await OptionAsync(name, os, onOs.Select(x => x.Inventory).ToList(), cancellationToken));
        }

        return options.Count == 0
            ? new ProhibitPreviewDto(name, NoHostMessage(name), options)
            : new ProhibitPreviewDto(name, null, options);
    }

    private async Task<ProhibitOptionDto> OptionAsync(
        string name, string os, IReadOnlyList<List<InstalledApplication>> hostInventories, CancellationToken cancellationToken)
    {
        // Installations under a manager a title can drive, with the id the manager knows them by. A row's manager is
        // its parent row on the same host (RegisterApplicationsCommandHandler), which every agent reports under the
        // catalog's name.
        var managed = new List<(RecognizedPackageManager Manager, string Id)>();
        foreach (var inventory in hostInventories)
        {
            var app = inventory.First(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));
            var parent = app.ParentApplicationId is { } parentId ? inventory.FirstOrDefault(a => a.Id == parentId) : null;
            if (parent is not null
                && PackageManagerCatalog.TryGet(parent.Name, out var manager)
                && manager.SupportsActions
                && string.Equals(manager.OperatingSystem, os, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(app.ApplicationIdentifier))
            {
                managed.Add((manager, app.ApplicationIdentifier!.Trim()));
            }
        }

        var hostCount = hostInventories.Count;
        string source, platform;
        string? managerName = null, packageId = null;
        int covered;
        if (managed.Count > 0)
        {
            // The group with the most hosts; a tie goes to the ordinal-smallest identifier, so the answer never
            // depends on the order the database returned rows in.
            var best = managed
                .GroupBy(m => (m.Manager.Name, Id: m.Id), new ManagerIdComparer())
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key.Id, StringComparer.Ordinal)
                .ThenBy(g => g.Key.Name, StringComparer.Ordinal)
                .First();
            source = PackageManagerSource;
            managerName = best.Key.Name;
            packageId = best.Key.Id;
            covered = best.Count();
            platform = PlatformBucket.ForPackageManager(managerName);
        }
        else
        {
            source = CustomSource;
            covered = hostCount;
            platform = os;
        }

        var existing = await _titles.FindAsync(name, platform, HostRole.EndUserDevice, cancellationToken);

        // The Software screen's own rule decides this, on a title of the shape Create would make. It is never added.
        var shape = SoftwareTitle.Create(name, platform, managerName, os, packageId, null, SoftwareMode.Prohibited, [], null);
        var script = await _scripts.ResolveAsync(shape, cancellationToken);

        return new ProhibitOptionDto(os, hostCount, source, managerName, packageId, covered, hostCount - covered, script.State, existing?.Id);
    }

    private sealed class ManagerIdComparer : IEqualityComparer<(string Name, string Id)>
    {
        public bool Equals((string Name, string Id) x, (string Name, string Id) y) =>
            string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase) && string.Equals(x.Id, y.Id, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Name, string Id) o) =>
            HashCode.Combine(o.Name.ToLowerInvariant(), o.Id.ToLowerInvariant());
    }
}
