using Kintsugi.Domain.Common;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// A piece of software Kintsugi should install, offer or remove: a package-manager id (winget,
/// Chocolatey, Homebrew, Flatpak, Snap) or a <em>custom</em> title whose script is an ordinary
/// AI-researched or hand-written upgrade path. What turns it into work on a host is the agent's
/// work list — <c>GetUpgradeStatusesQueryHandler</c> appends an <em>action row</em> for each title
/// that applies to the host and is not yet in the state its <see cref="Mode"/> wants.
/// </summary>
/// <remarks>
/// <para>
/// <strong>One signed script covers the app's whole life.</strong> A title has no script of its own.
/// A package-manager title runs its manager's one signed script, and a custom title runs the
/// upgrade path stored under its own name and OS; both gain <c>--install</c>/<c>--uninstall</c> beside
/// <c>--update-version</c>/<c>--update</c>. Once installed, the app shows up in inventory and is patched
/// like anything else.
/// </para>
/// <para>
/// <strong>The id is signed, not just the script.</strong> One signed winget script would otherwise
/// install whatever id the database names. <see cref="ActionSignature"/> covers
/// <see cref="CanonicalActionText"/> — the action, the manager, the name, the id and the secret names
/// — and is made only when an administrator saves, never at serve time, or it would vouch for whatever
/// the database holds. Every agent recomputes the same text and verifies it with the pinned key.
/// </para>
/// <para>
/// <strong>Assignment is "every host of this OS" or a list of hosts</strong>, the same shape as
/// <see cref="Baseline"/>: host ids rather than names, so a rename does not drop a host.
/// </para>
/// <para>
/// <strong>"Every host" can leave some out</strong> (<see cref="ExcludedHostIds"/>, IP-1179): a rule for the whole fleet
/// with a few exempt devices, such as a Prohibited app that developers keep. A named list of every other host was the
/// alternative and was rejected: it misses each host that enrols later, where "every host but these" covers it at its
/// first check-in. Exclusions exist only beside <see cref="AssignedToAllHosts"/>; <see cref="Assign"/> refuses them with a
/// named list rather than keeping a set that would mean nothing. Not in <see cref="CanonicalActionText"/>: like the
/// assignment, they decide which hosts are served a signed action, never what it does, so changing them re-signs nothing.
/// </para>
/// <para>
/// <strong>Every title is for one <see cref="HostRole"/>, and acts only on hosts of that role</strong> (IP-1141,
/// "servers should have their own rules"). A Required driver or a Prohibited remote-access tool written for laptops
/// must not reach a server, so "every host" means every host <em>of this title's role</em>, and a host of the other role
/// is never assigned, counted or pushed to. The role is fixed at creation, like the name and platform: moving a live
/// rule between the two sets at once would start or stop it acting on every host of both.
/// </para>
/// </remarks>
public class SoftwareTitle : BaseEntity
{
    public const int MaxNameLength = 255;
    public const int MaxPackageIdLength = 255;
    public const int MaxDetectAsLength = 255;
    public const int MaxSecretNames = 20;

    public const string InstallAction = "Install";
    public const string UninstallAction = "Uninstall";

    /// <summary>The display name, and the name the action row carries. Use the name Currently
    /// Installed shows for the app, so later upgrade rows resolve to the same name.</summary>
    public string Name { get; private set; } = default!;

    /// <summary>The upgrade-path bucket this title's script lives in: <c>pm:winget</c> and so on for a
    /// package-manager title, <c>Windows</c>/<c>macOS</c>/<c>Linux</c> for a custom one. With
    /// <see cref="Name"/>, the title's unique key.</summary>
    public string Platform { get; private set; } = default!;

    /// <summary>The catalog's name for the manager ("winget"), or null for a custom title.</summary>
    public string? PackageManager { get; private set; }

    /// <summary>The OS bucket a host must be in for this title to apply to it — the manager's own OS
    /// for a package-manager title, <see cref="Platform"/> for a custom one.</summary>
    public string OperatingSystem { get; private set; } = default!;

    /// <summary>The manager's id for the package. Always set for a package-manager title, never for a
    /// custom one, whose <c>--appId</c> is its <see cref="Name"/>.</summary>
    public string? PackageId { get; private set; }

    /// <summary>A name prefix that also counts as installed — "Microsoft 365" for an Office title whose
    /// inventory row carries a language suffix, say.</summary>
    public string? DetectAs { get; private set; }

    public SoftwareMode Mode { get; private set; }

    /// <summary>The kind of host this title acts on: end-user devices, or servers. Never changes after creation; see the
    /// remarks. Every title made before IP-1141 is an end-user one (the AddSoftwareTitleAndBaselineRole migration).</summary>
    public HostRole Role { get; private set; } = HostRole.EndUserDevice;

    /// <summary>
    /// "Wait until the PC's printers are in place": the uninstall row is served to a host only once every printer
    /// <c>PrinterAssignment.ServedTo</c> gives it reads Installed (IP-1092). Allowed only on a Prohibited Windows title,
    /// because it exists for one job: removing Printer Installer Client without leaving a PC with no way to print.
    /// Not in <see cref="CanonicalActionText"/>: it decides <em>when</em> a signed action is served, never what it does,
    /// like the assignment.
    /// </summary>
    public bool WaitForPrinters { get; private set; }

    /// <summary>The <see cref="ScriptSecret"/>s this title's script reads, by name. Each one arrives in
    /// the script's environment as <c>KINTSUGI_SECRET_&lt;NAME&gt;</c>.</summary>
    public List<string> SecretNames { get; private set; } = new();

    /// <summary>Applies to every host whose OS buckets as <see cref="OperatingSystem"/>, in addition to
    /// <see cref="AssignedHostIds"/>.</summary>
    public bool AssignedToAllHosts { get; private set; }

    public List<Guid> AssignedHostIds { get; private set; } = new();

    /// <summary>Hosts left out of an "every host" assignment (IP-1179). Empty unless <see cref="AssignedToAllHosts"/>
    /// is set, and empty for every title made before it (the AddSoftwareTitleExclusions migration). Host ids, like
    /// <see cref="AssignedHostIds"/>, so a rename keeps a host exempt; a removed host's id just stops matching.</summary>
    public List<Guid> ExcludedHostIds { get; private set; } = new();

    public string? AssignedBy { get; private set; }

    public string? CreatedBy { get; private set; }

    /// <summary>The server's signature over <see cref="CanonicalActionText"/>, set on every save.</summary>
    public string? ActionSignature { get; private set; }

    private SoftwareTitle()
    {
    }

    /// <param name="platform">The bucket — see <see cref="Platform"/>. The application layer derives it
    /// (and <paramref name="operatingSystem"/>) from <c>PackageManagerCatalog</c>, which the domain cannot
    /// see.</param>
    public static SoftwareTitle Create(
        string name,
        string platform,
        string? packageManager,
        string operatingSystem,
        string? packageId,
        string? detectAs,
        SoftwareMode mode,
        IEnumerable<string> secretNames,
        string? createdBy,
        bool waitForPrinters = false,
        HostRole role = HostRole.EndUserDevice)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new DomainException("A software title needs a name.");
        }

        if (string.IsNullOrWhiteSpace(platform) || string.IsNullOrWhiteSpace(operatingSystem))
        {
            throw new DomainException("A software title needs a platform.");
        }

        if (!Enum.IsDefined(role))
        {
            throw new DomainException($"'{role}' is not a kind of host a software title can be for.");
        }

        packageManager = Blank(packageManager);
        packageId = Blank(packageId);

        if (packageManager is not null && packageId is null)
        {
            throw new DomainException($"A {packageManager} title needs the package id {packageManager} knows it by.");
        }

        // The contract hands a custom script --appId <title name>, because the uninstall-registry key
        // or bundle id is not known before the install. A package id here would change that silently.
        if (packageManager is null && packageId is not null)
        {
            throw new DomainException("A custom title has no package id; its script finds the app itself. Use 'detected as' to match an inventory name.");
        }

        var title = new SoftwareTitle
        {
            Name = name.Trim(),
            Platform = platform,
            PackageManager = packageManager,
            OperatingSystem = operatingSystem,
            PackageId = packageId,
            Role = role,
            CreatedBy = createdBy
        };
        title.Apply(mode, detectAs, secretNames, waitForPrinters);
        return title;
    }

    /// <summary>Changes what can change after creation. Name, id and source cannot: to change those,
    /// delete the title and add it again. The caller re-signs (see <see cref="SetActionSignature"/>).</summary>
    public void Update(SoftwareMode mode, string? detectAs, IEnumerable<string> secretNames, bool waitForPrinters = false)
    {
        Apply(mode, detectAs, secretNames, waitForPrinters);
        MarkUpdated();
    }

    /// <summary>Replaces who this title applies to, exclusions included. An empty assignment is allowed: it stops the
    /// title acting anywhere without deleting it.</summary>
    /// <param name="excludedHostIds">Hosts an "every host" assignment leaves out. Refused with
    /// <paramref name="allHosts"/> false, since there is then no "every host" to leave them out of, and refused for a host
    /// that is also named, which would say both yes and no.</param>
    public void Assign(bool allHosts, IEnumerable<Guid> hostIds, string? assignedBy, IEnumerable<Guid>? excludedHostIds = null)
    {
        var named = hostIds.Distinct().ToList();
        var excluded = (excludedHostIds ?? Array.Empty<Guid>()).Distinct().ToList();
        if (excluded.Count > 0 && !allHosts)
        {
            throw new DomainException(ExclusionsNeedAllHosts);
        }

        if (excluded.Intersect(named).Any())
        {
            throw new DomainException("A host cannot be both named and exempt. Nothing was assigned.");
        }

        AssignedToAllHosts = allHosts;
        AssignedHostIds = named;
        ExcludedHostIds = excluded;
        AssignedBy = assignedBy;
        MarkUpdated();
    }

    /// <summary>Why exclusions were refused: what the entity and the assign handler both say.</summary>
    public const string ExclusionsNeedAllHosts =
        "Exempt hosts apply only to an assignment to all hosts: with named hosts, leave the host off the list instead. Nothing was assigned.";

    public void SetActionSignature(string? signature)
    {
        ActionSignature = signature;
    }

    /// <summary>Prohibited removes; Required and Self-service install.</summary>
    public string Action => Mode == SoftwareMode.Prohibited ? UninstallAction : InstallAction;

    /// <summary>What the script is passed as <c>--appId</c>, and what the action row's
    /// <c>applicationIdentifier</c> carries.</summary>
    public string ApplicationIdentifier => PackageId ?? Name;

    /// <summary>
    /// The exact text <see cref="ActionSignature"/> covers, and that every agent rebuilds from the row
    /// it is served before running it. Fixed by the IP-879 contract; the test vectors in
    /// <c>SoftwareTitleTests</c> and each agent's <c>upgrade.rs</c> pin it.
    /// </summary>
    /// <remarks>Secret names sort ordinally (byte order), which is what Rust's <c>sort</c> does on a
    /// <c>Vec&lt;String&gt;</c>, so both ends agree without a locale.</remarks>
    public string CanonicalActionText() =>
        CanonicalActionTextFor(Action, PackageManager, Name, ApplicationIdentifier, SecretNames);

    public static string CanonicalActionTextFor(
        string action, string? packageManager, string applicationName, string applicationIdentifier, IEnumerable<string> secretNames) =>
        "kintsugi-action-v1\n" + action + "\n" + (packageManager ?? "") + "\n" + applicationName + "\n" + applicationIdentifier + "\n"
        + string.Join(",", secretNames.OrderBy(n => n, StringComparer.Ordinal));

    /// <summary>Whether the assignment names this host, the host runs this title's OS, and the host is of this title's
    /// <see cref="Role"/>. A host of the other role is never assigned, even when its id is in <see cref="AssignedHostIds"/>:
    /// a host named while it was an end-user device and later detected as a server leaves this title's set at once.
    /// An excluded host is never assigned (IP-1179). Every reader asks this: the work list (through
    /// <see cref="AppliesTo"/>), the failure reconciler, the Software screen's counts and the host page, so an exempt host
    /// is neither served the action nor counted pending.</summary>
    public bool IsAssignedTo(Guid hostId, string hostOsBucket, HostRole hostRole) =>
        hostRole == Role
        && string.Equals(hostOsBucket, OperatingSystem, StringComparison.OrdinalIgnoreCase)
        && !ExcludedHostIds.Contains(hostId)
        && (AssignedToAllHosts || AssignedHostIds.Contains(hostId));

    /// <summary>Why a host of <paramref name="hostRole"/> cannot be one of this title's, or null when it can. What the
    /// assignment validator and <see cref="WhyNotInstallableOn"/> both say, so the two read the same.</summary>
    public string? WhyNotForRole(HostRole hostRole) =>
        hostRole == Role ? null : $"'{Name}' is a rule for {RoleName(Role)}, and this host is {RoleNoun(hostRole)}.";

    /// <summary>"end-user devices" / "servers": how a message names the hosts of a role.</summary>
    public static string RoleName(HostRole role) => role == HostRole.Server ? "servers" : "end-user devices";

    private static string RoleNoun(HostRole role) => role == HostRole.Server ? "a server" : "an end-user device";

    /// <summary>Whether the host has this title's package manager — its own inventory row, which every
    /// agent reports under the catalog's name. Always true for a custom title.</summary>
    public bool HasPackageManager(IEnumerable<InstalledApplication> inventory) =>
        PackageManager is null || inventory.Any(a => string.Equals(a.Name, PackageManager, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether this title should act on the host at all. A package-manager title on a host without that
    /// manager does not apply — it is not applicable, which is never a failure.
    /// </summary>
    public bool AppliesTo(Guid hostId, string hostOsBucket, HostRole hostRole, IEnumerable<InstalledApplication> inventory) =>
        IsAssignedTo(hostId, hostOsBucket, hostRole) && HasPackageManager(inventory);

    /// <summary>
    /// Why an administrator cannot push this title to a host from its page, or null when they can. Assignment
    /// is not asked: a push installs on that one host whether or not the title is assigned to it. The work
    /// list (<c>GetUpgradeStatusesQueryHandler</c>) and the push itself (<c>InstallSoftwareTitleOnHostCommand</c>)
    /// both ask this, so a push the server accepts is always one it then serves. The host's role <em>is</em> asked: a
    /// push is still one of this title's rules acting, and a server takes only servers' titles (IP-1141).
    /// </summary>
    public string? WhyNotInstallableOn(string hostOsBucket, HostRole hostRole, IEnumerable<InstalledApplication> inventory)
    {
        if (Mode == SoftwareMode.Prohibited)
        {
            return $"'{Name}' is Prohibited: Kintsugi removes it, so there is nothing to install.";
        }

        if (WhyNotForRole(hostRole) is { } wrongRole)
        {
            return wrongRole;
        }

        if (!string.Equals(hostOsBucket, OperatingSystem, StringComparison.OrdinalIgnoreCase))
        {
            return $"'{Name}' is for {OperatingSystem} hosts.";
        }

        return HasPackageManager(inventory) ? null : $"'{Name}' installs through {PackageManager}, which this host does not have.";
    }

    /// <summary>
    /// Whether the software is on the host: any inventory row whose identifier is the package id, whose
    /// name is the title's name, or whose name starts with <see cref="DetectAs"/>, all ignoring case.
    /// The exact-name match is what guarantees an install row never shares a name with an inventory row.
    /// </summary>
    public bool IsInstalledOn(IEnumerable<InstalledApplication> inventory) => DetectedIn(inventory).Any();

    /// <summary>The inventory rows <see cref="IsInstalledOn"/> matched — the rows a Prohibited title
    /// keeps off the work list.</summary>
    public IEnumerable<InstalledApplication> DetectedIn(IEnumerable<InstalledApplication> inventory) =>
        inventory.Where(Matches);

    private bool Matches(InstalledApplication app) => Detects(app.Name, app.ApplicationIdentifier);

    /// <summary>
    /// Whether an application of this name (and package identifier, when known) is one this title detects: the matcher
    /// <see cref="IsInstalledOn"/> applies to each inventory row, usable without a row. The failure reconciler asks it
    /// about a failed upgrade's application, which may no longer be in the inventory at all (IP-1191).
    /// </summary>
    public bool Detects(string applicationName, string? applicationIdentifier = null) =>
        (PackageId is not null && string.Equals(applicationIdentifier, PackageId, StringComparison.OrdinalIgnoreCase))
        || string.Equals(applicationName, Name, StringComparison.OrdinalIgnoreCase)
        || (DetectAs is not null && applicationName.StartsWith(DetectAs, StringComparison.OrdinalIgnoreCase));

    private void Apply(SoftwareMode mode, string? detectAs, IEnumerable<string> secretNames, bool waitForPrinters)
    {
        if (!Enum.IsDefined(mode))
        {
            throw new DomainException($"'{mode}' is not a software mode.");
        }

        if (waitForPrinters && WhyCannotWaitForPrinters(mode, OperatingSystem) is { } why)
        {
            throw new DomainException(why);
        }

        var names = secretNames.Select(n => n.Trim()).Distinct(StringComparer.Ordinal).ToList();
        var invalid = names.Where(n => !ScriptSecret.IsValidName(n)).ToList();
        if (invalid.Count > 0)
        {
            throw new DomainException("Not a valid secret name: " + string.Join(", ", invalid) + ". " + ScriptSecret.NameRule);
        }

        if (names.Count > MaxSecretNames)
        {
            throw new DomainException($"A title can use at most {MaxSecretNames} secrets.");
        }

        Mode = mode;
        WaitForPrinters = waitForPrinters;
        DetectAs = Blank(detectAs);
        SecretNames = names.OrderBy(n => n, StringComparer.Ordinal).ToList();
    }

    /// <summary>Why a title of this mode and OS cannot carry <see cref="WaitForPrinters"/>, or null when it can. The entity
    /// and both save validators ask this, so the message under the field is the rule itself.</summary>
    public static string? WhyCannotWaitForPrinters(SoftwareMode mode, string? operatingSystem)
    {
        if (mode != SoftwareMode.Prohibited)
        {
            return "Waiting for printers applies only to a Prohibited title: it holds back a removal.";
        }

        // "Windows" is PlatformBucket.Windows, which the domain cannot see. Only the Windows agent installs printers.
        return string.Equals(operatingSystem, "Windows", StringComparison.OrdinalIgnoreCase)
            ? null
            : "Waiting for printers applies only to a Windows title: only Windows PCs get printers from Kintsugi.";
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
