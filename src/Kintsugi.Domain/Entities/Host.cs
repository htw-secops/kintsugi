using Kintsugi.Domain.Common;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

public class Host : BaseEntity
{
    public string Hostname { get; private set; } = default!;
    public string SerialNumber { get; private set; } = default!;
    public string? OperatingSystem { get; private set; }
    public string? IpAddress { get; private set; }

    /// <summary>
    /// The address the host's last check-in reached the server from: its office's internet address when it is in an
    /// office, a home or mobile one when it is not. Seen by the server rather than reported by the agent, so an agent
    /// cannot claim one. <see cref="IpAddress"/> says which office subnet a PC is on; this says whether that subnet is
    /// HTW's at all, which a home router that happens to use an office's range cannot fake (see
    /// <see cref="PrinterSettings.Admits"/>). Null until the host's first check-in after it was added.
    /// </summary>
    public string? PublicIpAddress { get; private set; }

    public HostStatus Status { get; private set; } = HostStatus.Unknown;
    public DateTimeOffset? LastSeenUtc { get; private set; }

    /// <summary>Whether the host's own standard update check (e.g. <c>softwareupdate -l</c> on
    /// macOS) found a pending OS update at last check-in. Null when never reported.</summary>
    public bool? OperatingSystemUpdateAvailable { get; private set; }

    /// <summary>When the server first saw <see cref="OperatingSystemUpdateAvailable"/> turn true, kept while it stays true
    /// and cleared when it turns false. It is what the macOS and Linux "behind" grace counts from. Null when no update is
    /// pending, or when the host was already pending before this was recorded (it then starts at its next check-in).</summary>
    public DateTimeOffset? OperatingSystemUpdateAvailableSinceUtc { get; private set; }

    /// <summary>The OS version that check found available, when known. Null if no update is
    /// available, or the reporting agent couldn't determine a version for it.</summary>
    public string? OperatingSystemLatestVersion { get; private set; }

    /// <summary>
    /// The operating system's own machine-readable identifier, when the agent reports one:
    /// os-release's <c>ID</c> on Linux (<c>ubuntu</c>, <c>debian</c>, <c>fedora</c>). Null on
    /// macOS and Windows, where <see cref="OperatingSystem"/> already identifies the product
    /// unambiguously, and null from any agent predating the release that sends it.
    /// </summary>
    /// <remarks>
    /// Reported rather than parsed out of <see cref="OperatingSystem"/> because that string is
    /// <c>PRETTY_NAME</c>, which is prose: "Ubuntu 24.04.1 LTS", "openSUSE Leap 15.6" and
    /// "Alpine v3.20" share no grammar, and the vulnerability assessment needs a stable key to
    /// hang a CPE mapping off. See each agent's <c>system_info::operating_system</c>.
    /// </remarks>
    public string? OperatingSystemId { get; private set; }

    /// <summary>
    /// The operating system's own machine-readable version, when the agent reports one:
    /// os-release's <c>VERSION_ID</c> on Linux (<c>24.04</c>), and the full build with its update
    /// revision on Windows (<c>22631.4317</c>).
    /// </summary>
    /// <remarks>
    /// On Windows this is what makes an OS assessment honest rather than alarming.
    /// <see cref="OperatingSystem"/> carries only the major build — "Windows 11 Pro 23H2 (22631)"
    /// — and NVD's ranges are evaluated against the revision: querying build 22631.4317 returns
    /// 1355 CVEs where 22631.6000 returns 793, so assuming revision zero reports nearly every
    /// Windows CVE ever filed against a fully patched machine. Null from an agent predating the
    /// release that sends it, which <c>OperatingSystemSubject</c> reports as an approximate
    /// assessment rather than silently guessing.
    /// </remarks>
    public string? OperatingSystemVersionId { get; private set; }

    /// <summary>The version of the agent binary that last checked in, as it reports itself
    /// (each agent's <c>RegisterHostRequest.agent_version</c>, from <c>CARGO_PKG_VERSION</c>).
    /// Null until a release that reports one has checked in; older agents omit the field.</summary>
    public string? AgentVersion { get; private set; }

    /// <summary>When this host first reported that it needs a restart for updates it has already
    /// installed, or null when it does not (or has never said). Cleared when the host reports that it
    /// no longer does — which is how the Hosts screen learns that somebody restarted it.</summary>
    public DateTimeOffset? RestartRequiredSinceUtc { get; private set; }

    /// <summary>What asked for the restart, as the host names it ("linux-image-6.8.0-52-generic").
    /// Null when the host did not say, or when no restart is needed.</summary>
    public string? RestartRequiredBecause { get; private set; }

    /// <summary>Longest <see cref="RestartRequiredBecause"/> kept, matching its column.</summary>
    public const int MaxRestartBecauseLength = 500;

    /// <summary>When an administrator put this host in maintenance mode, or null when it is not in it. While it
    /// is in it (<see cref="IsInMaintenance"/>) the server gives the host no patch work and refuses Patch now.</summary>
    public DateTimeOffset? MaintenanceSinceUtc { get; private set; }

    /// <summary>When maintenance mode ends by itself. Null means it lasts until an administrator ends it. A time
    /// in the past means it has already ended: nothing needs to clear it.</summary>
    public DateTimeOffset? MaintenanceUntilUtc { get; private set; }

    /// <summary>Why the host is in maintenance mode, as the administrator wrote it.</summary>
    public string? MaintenanceReason { get; private set; }

    /// <summary>Longest <see cref="MaintenanceReason"/> kept, matching its column.</summary>
    public const int MaxMaintenanceReasonLength = 500;

    /// <summary>True while maintenance mode is on and has not reached its end time.</summary>
    public bool IsInMaintenance(DateTimeOffset now) =>
        MaintenanceSinceUtc is not null && (MaintenanceUntilUtc is null || MaintenanceUntilUtc > now);

    /// <summary>Puts the host in maintenance mode. Asking again replaces the end time and the reason and keeps the
    /// original start, so "in maintenance since" stays true.</summary>
    public void StartMaintenance(DateTimeOffset now, DateTimeOffset? until, string? reason)
    {
        if (until is not null && until <= now)
        {
            throw new DomainException("The end of maintenance mode must be in the future.");
        }

        MaintenanceSinceUtc = IsInMaintenance(now) ? MaintenanceSinceUtc : now;
        MaintenanceUntilUtc = until;
        MaintenanceReason = Truncate(reason, MaxMaintenanceReasonLength);
    }

    /// <summary>Takes the host out of maintenance mode. Returns false when it was not in it.</summary>
    public bool EndMaintenance(DateTimeOffset now)
    {
        var was = IsInMaintenance(now);
        MaintenanceSinceUtc = null;
        MaintenanceUntilUtc = null;
        MaintenanceReason = null;
        return was;
    }

    /// <summary>Who was logged on at the last check-in that found anybody, as the agent names them:
    /// the console owner on macOS, each interactive session's account on Windows, each
    /// <c>loginctl</c> user on Linux, comma-separated. Kept rather than cleared when a check-in finds
    /// nobody, so the Hosts search still finds a laptop by its owner while it sits at the login
    /// window. Null until an agent that reports it has found somebody.</summary>
    public string? LastLoggedInUser { get; private set; }

    /// <summary>Longest <see cref="LastLoggedInUser"/> kept, matching its column.</summary>
    public const int MaxLastLoggedInUserLength = 255;

    /// <summary>The Windows agent's servicing report (restart pending, last scan, update policy), as the JSON it
    /// sent. Stored to be seen, not judged: see <see cref="RecordWindowsUpdateState"/>.</summary>
    public string? WindowsUpdateStateJson { get; private set; }

    /// <summary>Longest <see cref="WindowsUpdateStateJson"/> kept, matching its column.</summary>
    public const int MaxWindowsUpdateStateLength = 4000;

    /// <summary>What the PC is made of (machine, cellular, external monitors), as the Windows agent last reported it,
    /// already checked by <c>HardwareInventory.Read</c> in the Application layer (IP-1135). Kept whole and replaced
    /// whole, like <see cref="WindowsUpdateStateJson"/>: see <see cref="RecordHardwareInventory"/>.</summary>
    public string? HardwareInventoryJson { get; private set; }

    /// <summary>When <see cref="HardwareInventoryJson"/> arrived. The agent resends an unchanged inventory once a day, so
    /// this is at most a day older than the facts while the PC checks in.</summary>
    public DateTimeOffset? HardwareInventoryReportedUtc { get; private set; }

    /// <summary>Longest <see cref="HardwareInventoryJson"/> kept. The checked record cannot reach it (every string is cut
    /// to 255 and every list capped); this is a guard against a bug, like <see cref="MaxWindowsUpdateStateLength"/>.</summary>
    public const int MaxHardwareInventoryLength = 131072;

    /// <summary>Whether the person signed in at the console had a Kintsugi tray app running, at the last
    /// check-in that could tell (IP-994). False is a PC whose user gets no icon and no patch prompts while
    /// its service checks in as usual, which <see cref="Kintsugi.Domain.Enums.HostStatus"/> alone reads as
    /// fine. Null until an agent that reports it has: only the Windows agent does, from 0.38.0. Kept rather
    /// than cleared when a check-in has nothing to say (nobody signed in), as <see cref="LastLoggedInUser"/> is.</summary>
    public bool? TrayRunning { get; private set; }

    /// <summary>The system volume's encryption as the agent last reported it (IP-1011): one of
    /// <see cref="DiskEncryptionStates"/> — BitLocker on Windows, FileVault on macOS, LUKS on Linux. Null until an agent
    /// that reports it has checked in. Kept when a check-in says nothing, as <see cref="TrayRunning"/> is.</summary>
    public string? DiskEncryption { get; private set; }

    /// <summary>When a check-in last reported a <i>definite</i> <see cref="DiskEncryption"/> (<c>on</c>, <c>off</c> or
    /// <c>suspended</c>), as opposed to <c>unknown</c> (IP-1189). It bounds how long <see cref="RecordDiskEncryption"/>
    /// holds that answer through <c>unknown</c> reports. Null until the first definite report after the column was
    /// added; there is no backfill.</summary>
    public DateTimeOffset? DiskEncryptionReadUtc { get; private set; }

    /// <summary>How long a definite <see cref="DiskEncryption"/> survives <c>unknown</c> reports (IP-1189).</summary>
    public static readonly TimeSpan DiskEncryptionUnknownGrace = TimeSpan.FromDays(7);

    /// <summary>Whether this host is an end-user device or a server, as its agent last detected it (IP-1128). Every host
    /// starts as <see cref="HostRole.EndUserDevice"/>, and a check-in that says nothing (macOS, an older agent) keeps
    /// what is stored, as <see cref="TrayRunning"/> is kept. See <see cref="RecordRole"/>.</summary>
    public HostRole Role { get; private set; } = HostRole.EndUserDevice;

    /// <summary>When this server may patch itself (IP-1130), set by an administrator. Every host starts in
    /// <see cref="ServerPatchMode.Manual"/>, so a newly detected server patches nothing until somebody says so. Means nothing
    /// on an end-user device: the check-in answer carries it only for a server. See <see cref="ServerPatchDecision"/>.</summary>
    public ServerPatchMode PatchMode { get; private set; } = ServerPatchMode.Manual;

    /// <summary>The weekly window, kept as four columns. All four are set together or all are null; a window saved once
    /// is kept when the mode moves away from <see cref="ServerPatchMode.Window"/>, so switching back finds it again.</summary>
    public DayOfWeek? PatchWindowDay { get; private set; }
    public TimeOnly? PatchWindowStart { get; private set; }
    public int? PatchWindowHours { get; private set; }
    public string? PatchWindowTimeZone { get; private set; }

    /// <summary>The window as one value, or null when none has been saved. Also null when the stored zone is one this
    /// server no longer knows (a tzdata change): the window is then never open, which is the safe way to be wrong, and it is
    /// read on every check-in, which must not fail over it.</summary>
    public ServerPatchWindow? PatchWindow =>
        PatchWindowDay is { } day && PatchWindowStart is { } start && PatchWindowHours is { } hours && PatchWindowTimeZone is { } zone
            ? ServerPatchWindow.TryCreate(day, start, hours, zone)
            : null;

    /// <summary>When an administrator last pressed Do now. Pending (<see cref="PatchRunPending"/>) until the agent reports a
    /// server run that finished after it.</summary>
    public DateTimeOffset? PatchRunRequestedUtc { get; private set; }

    /// <summary>When this server's agent last finished a server patch run, as it reported on its next check-in
    /// (<c>RegisterHostRequest.serverRunFinishedUtc</c>, IP-1131). Shown as "Last patched".</summary>
    public DateTimeOffset? LastServerRunFinishedUtc { get; private set; }

    /// <summary>When the host last booted, as its agent last reported it (<c>RegisterHostRequest.lastBootUtc</c>, IP-1131):
    /// <c>GetTickCount64</c> on Windows, <c>btime</c> on Linux. The Servers view shows it as uptime, which is how an
    /// administrator sees whether a server run's only-if-needed restart happened. Null until an agent that reports it has
    /// checked in; kept when a check-in says nothing. See <see cref="RecordLastBoot"/>.</summary>
    public DateTimeOffset? LastBootUtc { get; private set; }

    /// <summary>The kernel the host is running (<c>uname -r</c>, "6.8.0-138-generic"), as its Linux agent last reported it
    /// (IP-1340). Package findings for a kernel package of another ABI are "installed, not running" and not counted. Null until
    /// an agent that reports it has checked in, and for Windows and macOS; kept when a check-in says nothing. See
    /// <see cref="RecordRunningKernel"/>.</summary>
    public string? RunningKernel { get; private set; }

    public const int MaxRunningKernelLength = 128;

    /// <summary>Whether a Do now is waiting: one was pressed and no run has finished since.</summary>
    public bool PatchRunPending =>
        PatchRunRequestedUtc is { } requested && (LastServerRunFinishedUtc is not { } finished || finished <= requested);

    /// <summary>The words an agent may send for <see cref="DiskEncryption"/>. <c>suspended</c> is encrypted with
    /// protection suspended (a BitLocker state); <c>unknown</c> is a check that ran and could not tell, which is
    /// different from null, an agent that never looked.</summary>
    public static readonly IReadOnlySet<string> DiskEncryptionStates =
        new HashSet<string>(StringComparer.Ordinal) { "on", "off", "suspended", "unknown" };

    /// <summary>Windows Update policy as the host last reported it (see <see cref="WindowsUpdateReport"/>). Null in every
    /// one of these means the policy key is not set on the machine, or the agent is not a Windows one that reports it.</summary>
    public string? WuWsusServer { get; private set; }
    public bool? WuUseWsusServer { get; private set; }
    public bool? WuDeferQualityUpdates { get; private set; }
    public int? WuDeferQualityUpdatesDays { get; private set; }
    public string? WuTargetReleaseVersion { get; private set; }
    public bool? WuNoAutoUpdate { get; private set; }
    public bool? WuPauseQualityUpdates { get; private set; }
    public bool? WuPauseFeatureUpdates { get; private set; }

    /// <summary>The agent's last update search: when, Windows' result code, how many updates it found. Kept when a later
    /// check-in has no scan (the search failed), so it always says what the last successful one found.</summary>
    public DateTimeOffset? WuScanAtUtc { get; private set; }
    public int? WuScanResultCode { get; private set; }
    public int? WuScanUpdatesFound { get; private set; }

    // The pending list is replaced in full. A later empty list cannot make an older
    // installation evidence of a repair after a Framework update was offered again.
    public DateTimeOffset? LastFrameworkOfferUtc { get; private set; }

    public void ObserveFrameworkOffer(string title, DateTimeOffset reportedUtc)
    {
        if (title.Contains(".NET Framework Security Update (KB", StringComparison.OrdinalIgnoreCase) &&
            (LastFrameworkOfferUtc == null || reportedUtc > LastFrameworkOfferUtc))
            LastFrameworkOfferUtc = reportedUtc;
    }
    public DateTimeOffset? WuLastDetectUtc { get; private set; }

    /// <summary>Longest WSUS address or target release kept. The columns are unbounded text, so this cut is the only limit.</summary>
    public const int MaxWuTextLength = 255;

    /// <summary>Set once an admin has asked for this host to be removed — the next check-in's
    /// response tells the agent to uninstall itself completely from the host machine. See
    /// <see cref="RequestRemoval"/> and <see cref="DeletedAtUtc"/>.</summary>
    public bool RemovalRequested { get; private set; }

    /// <summary>Soft-delete marker set the moment removal is requested, not when the agent
    /// eventually confirms it — this is what hides the host from the hosts list immediately. The
    /// row itself is only ever hard-deleted, once that confirmation actually arrives.</summary>
    public DateTimeOffset? DeletedAtUtc { get; private set; }

    /// <summary>Device location (IP-1218): this host's own switch, or null for "use the fleet setting"
    /// (<see cref="LocationSettings.Enabled"/>). The effective value is resolved in one place, <c>LocationPolicyResolver</c>.</summary>
    public bool? LocationEnabledOverride { get; private set; }

    /// <summary>This host's own location interval in minutes, or null for the fleet's.</summary>
    public int? LocationIntervalMinutesOverride { get; private set; }

    /// <summary>How the agent's last location attempt went, set by every report; null until one arrives.</summary>
    public LocationStatus? LocationStatus { get; private set; }

    public string? LocationStatusDetail { get; private set; }

    public DateTimeOffset? LocationStatusUtc { get; private set; }

    public const int MaxLocationStatusDetailLength = 500;

    /// <summary>Sets or clears (null) this host's location overrides. An interval outside the allowed range is refused.</summary>
    public void SetLocationOverride(bool? enabled, int? intervalMinutes)
    {
        if (intervalMinutes is { } minutes && !LocationSettings.IsValidInterval(minutes))
        {
            throw new DomainException(
                $"The interval must be between {LocationSettings.MinIntervalMinutes} and {LocationSettings.MaxIntervalMinutes} minutes.");
        }

        LocationEnabledOverride = enabled;
        LocationIntervalMinutesOverride = intervalMinutes;
    }

    /// <summary>Records what the agent said about its last attempt. The detail is cut to the column, not refused: a
    /// display string must never fail the report that carries it.</summary>
    public void RecordLocationStatus(LocationStatus status, string? detail, DateTimeOffset now)
    {
        LocationStatus = status;
        LocationStatusDetail = Truncate(detail, MaxLocationStatusDetailLength);
        LocationStatusUtc = now;
    }

    /// <summary>Longest department, location or organization kept.</summary>
    public const int MaxProfileTextLength = 100;

    public const int MaxModelLength = 150;
    public const int MaxAssignedNameLength = 150;

    /// <summary>The longest an email address can be (RFC 5321).</summary>
    public const int MaxAssignedEmailLength = 254;

    /// <summary>The organization this host belongs to in the inventory ("HTW"). Set by an administrator or an
    /// import, never by the agent, which cannot know it. Null until someone sets it.</summary>
    public string? Organization { get; private set; }

    /// <summary>The department of the person the device is assigned to, as the inventory (Snipe-IT) names it.</summary>
    public string? Department { get; private set; }

    public string? Location { get; private set; }

    /// <summary>The hardware model ("Surface Laptop 7"). Comes from an import for now; no agent reports it yet.</summary>
    public string? Model { get; private set; }

    /// <summary>Who the device is assigned to. **Optional and personal data**: only ever filled by an import the
    /// administrator chose to include it in. The Hosts list never carries it (only a short form, see
    /// AssignedPerson.ShortName); the full name and the email are read through a reveal that is recorded.</summary>
    public string? AssignedName { get; private set; }

    public string? AssignedEmail { get; private set; }

    /// <summary>The last day the manufacturer covers this device, the latest of all its warranties and care packs.
    /// Looked up by serial number from the manufacturer itself (<c>LookUpWarrantiesCommandHandler</c>), never from
    /// another management tool. Null with <see cref="WarrantyCheckedUtc"/> set means no vendor asked knew the serial.</summary>
    public DateTimeOffset? WarrantyEndsUtc { get; private set; }

    /// <summary>Which manufacturer answered, one of <see cref="WarrantySettings"/>' source names. Null when none has.</summary>
    public string? WarrantySource { get; private set; }

    /// <summary>When a vendor last gave a definite answer for this serial, found or not. A lookup that failed
    /// (a timeout, a refused token) leaves it alone so the host is asked again on the next run.</summary>
    public DateTimeOffset? WarrantyCheckedUtc { get; private set; }

    private Host()
    {
    }

    public Host(
        string hostname,
        string serialNumber,
        string? operatingSystem = null,
        string? ipAddress = null,
        bool? operatingSystemUpdateAvailable = null,
        string? operatingSystemLatestVersion = null,
        string? agentVersion = null,
        string? operatingSystemId = null,
        string? operatingSystemVersionId = null)
    {
        if (string.IsNullOrWhiteSpace(hostname))
        {
            throw new DomainException("Hostname is required.");
        }

        if (string.IsNullOrWhiteSpace(serialNumber))
        {
            throw new DomainException("Serial number is required.");
        }

        Hostname = hostname;
        SerialNumber = serialNumber;
        OperatingSystem = operatingSystem;
        IpAddress = ipAddress;
        NoteUpdateAvailable(operatingSystemUpdateAvailable);
        OperatingSystemLatestVersion = operatingSystemLatestVersion;
        AgentVersion = agentVersion;
        OperatingSystemId = operatingSystemId;
        OperatingSystemVersionId = operatingSystemVersionId;
    }

    /// <summary>
    /// Sets the inventory details of this host. For each argument: <c>null</c> keeps what is there, an empty or
    /// blank text clears it, and anything else replaces it. Returns the names of the fields that actually changed
    /// (empty when nothing did), which is what goes on the timeline.
    /// </summary>
    public IReadOnlyList<string> SetProfile(
        string? organization = null,
        string? department = null,
        string? location = null,
        string? model = null,
        string? assignedName = null,
        string? assignedEmail = null)
    {
        var changed = new List<string>();

        string? Apply(string label, string? current, string? requested, int max)
        {
            if (requested is null)
            {
                return current;
            }

            var value = requested.Trim();
            if (value.Length > max)
            {
                throw new DomainException($"{label} is longer than {max} characters.");
            }

            var next = value.Length == 0 ? null : value;
            if (!string.Equals(next, current, StringComparison.Ordinal))
            {
                changed.Add(label);
            }

            return next;
        }

        Organization = Apply("Organization", Organization, organization, MaxProfileTextLength);
        Department = Apply("Department", Department, department, MaxProfileTextLength);
        Location = Apply("Location", Location, location, MaxProfileTextLength);
        Model = Apply("Model", Model, model, MaxModelLength);
        AssignedName = Apply("Assigned name", AssignedName, assignedName, MaxAssignedNameLength);
        AssignedEmail = Apply("Assigned email", AssignedEmail, assignedEmail, MaxAssignedEmailLength);

        if (changed.Count > 0)
        {
            MarkUpdated();
        }

        return changed;
    }

    public void RecordHeartbeat(HostStatus status)
    {
        Status = status;
        LastSeenUtc = DateTimeOffset.UtcNow;
        MarkUpdated();
    }

    /// <summary>
    /// How long a host may go without checking in before it reads as offline. Agents check in
    /// once an hour (see <c>ICheckInLoadBalancer</c>, which spreads those check-ins across the
    /// hour), so two hours means a host has missed one entirely rather than merely run a few
    /// minutes late — a reassigned check-in minute or a slow network must not flicker it offline.
    /// </summary>
    public static readonly TimeSpan OnlineWindow = TimeSpan.FromHours(2);

    /// <summary>
    /// The status to display, as of <paramref name="now"/>. <see cref="Status"/> is what the agent
    /// last reported — every check-in writes <see cref="HostStatus.Online"/>, and nothing ever
    /// writes anything else — so read alone it says a host is online forever after its first
    /// check-in. This ages it: an online host whose <see cref="LastSeenUtc"/> is older than
    /// <see cref="OnlineWindow"/> is <see cref="HostStatus.Offline"/>. Derived at read time rather
    /// than by a background sweep so it is never stale, and pure so it can be pinned by a test.
    /// </summary>
    public HostStatus StatusAt(DateTimeOffset now)
    {
        if (Status != HostStatus.Online)
        {
            return Status;
        }

        return LastSeenUtc is { } lastSeen && now - lastSeen <= OnlineWindow
            ? HostStatus.Online
            : HostStatus.Offline;
    }

    /// <summary>Sets the pending-update flag and keeps its start time: the first true stamps it, later trues leave it, false clears it.</summary>
    private void NoteUpdateAvailable(bool? available)
    {
        OperatingSystemUpdateAvailable = available;
        if (available == true)
        {
            OperatingSystemUpdateAvailableSinceUtc ??= DateTimeOffset.UtcNow;
        }
        else if (available == false)
        {
            OperatingSystemUpdateAvailableSinceUtc = null;
        }
    }

    public void Reregister(
        string hostname,
        string? operatingSystem,
        string? ipAddress,
        bool? operatingSystemUpdateAvailable = null,
        string? operatingSystemLatestVersion = null,
        string? agentVersion = null,
        string? operatingSystemId = null,
        string? operatingSystemVersionId = null,
        bool? restartRequired = null,
        string? restartBecause = null)
    {
        if (string.IsNullOrWhiteSpace(hostname))
        {
            throw new DomainException("Hostname is required.");
        }

        Hostname = hostname;

        if (operatingSystem is not null)
        {
            // An old revision can belong to a different release. Never borrow it across
            // a change of OS identity, even when this particular agent omits the new facts.
            if (!string.Equals(OperatingSystem, operatingSystem, StringComparison.OrdinalIgnoreCase))
            {
                OperatingSystemId = null;
                OperatingSystemVersionId = null;
            }
            OperatingSystem = operatingSystem;
        }

        if (ipAddress is not null)
        {
            IpAddress = ipAddress;
        }

        // Null means "not reported this time" (an agent that can't run the check at all), left
        // as-is; an explicit false (checked, nothing pending) still overwrites a stale true.
        if (operatingSystemUpdateAvailable is not null)
        {
            NoteUpdateAvailable(operatingSystemUpdateAvailable);
        }

        if (operatingSystemLatestVersion is not null)
        {
            OperatingSystemLatestVersion = operatingSystemLatestVersion;
        }
        else if (operatingSystemUpdateAvailable == false)
        {
            // A definitive "nothing pending" clears any previously reported target version too,
            // rather than leaving e.g. "15.1" displayed once the host is already caught up.
            OperatingSystemLatestVersion = null;
        }

        // Same null-means-not-reported rule: an older agent that never sends the field must not
        // erase the version a newer build reported before a downgrade or reinstall.
        if (agentVersion is not null)
        {
            AgentVersion = agentVersion;
        }

        // Same null-means-not-reported rule again, and it matters most here: these two arrive only
        // from agents new enough to send them, and blanking them on a mixed-version fleet would
        // downgrade a host's OS assessment back to approximate every time an older sibling binary
        // happened to check in from the same machine.
        if (operatingSystemId is not null)
        {
            OperatingSystemId = operatingSystemId;
        }

        if (operatingSystemVersionId is not null)
        {
            OperatingSystemVersionId = operatingSystemVersionId;
        }

        RecordRestartState(restartRequired, restartBecause, DateTimeOffset.UtcNow);

        RecordHeartbeat(HostStatus.Online);
    }

    /// <summary>
    /// Records what the host says about needing a restart. Null means "not reported" — an agent that
    /// cannot tell (every agent but the Linux one today, and any Linux agent that predates the field) —
    /// and leaves what is stored alone, the same rule as every other optional field here. An explicit
    /// true starts the clock once and keeps it, so "since" is when it was first needed and not the
    /// last check-in; an explicit false clears both.
    /// </summary>
    public void RecordRestartState(bool? restartRequired, string? restartBecause, DateTimeOffset now)
    {
        if (restartRequired is null)
        {
            return;
        }

        if (restartRequired == true)
        {
            RestartRequiredSinceUtc ??= now;
            RestartRequiredBecause = Truncate(restartBecause, MaxRestartBecauseLength);
            return;
        }

        RestartRequiredSinceUtc = null;
        RestartRequiredBecause = null;
    }

    /// <summary>Records the address this check-in came from. Null (a check-in the server saw no address for) keeps the
    /// last one rather than forgetting it.</summary>
    public void RecordPublicIpAddress(string? publicIpAddress)
    {
        if (!string.IsNullOrWhiteSpace(publicIpAddress))
        {
            PublicIpAddress = Truncate(publicIpAddress.Trim(), 45);
        }
    }

    /// <summary>
    /// Records who the host says is logged on. Null or blank means nobody is, or an agent that
    /// predates the field, and leaves the last name alone — see <see cref="LastLoggedInUser"/>. Cut
    /// to the column rather than refused, for the reason <see cref="RecordRestartState"/> gives: a
    /// display string must never fail the check-in that carries it.
    /// </summary>
    public void RecordLoggedInUser(string? loggedInUser)
    {
        if (!string.IsNullOrWhiteSpace(loggedInUser))
        {
            LastLoggedInUser = Truncate(loggedInUser.Trim(), MaxLastLoggedInUserLength);
        }
    }

    /// <summary>Numbers outside these are an agent's bug, not a reason to refuse the check-in: they are kept as unknown.</summary>
    public const int MaxWuDeferDays = 1000;
    public const int MaxWuUpdatesFound = 100000;

    /// <summary>Records the Windows Update policy and scan a Windows agent reported. Null means an agent that does not
    /// report it and changes nothing. The policy is replaced whole, so a key an administrator removed clears here too; the
    /// scan only moves when there is one, because a failed search says nothing about the last good one.</summary>
    public void RecordWindowsUpdate(WindowsUpdateReport? report)
    {
        if (report is null)
        {
            return;
        }

        WuWsusServer = Truncate(report.WsusServer?.Trim(), MaxWuTextLength);
        WuUseWsusServer = report.UseWsusServer;
        WuDeferQualityUpdates = report.DeferQualityUpdates;
        WuDeferQualityUpdatesDays = report.DeferQualityUpdatesDays is >= 0 and <= MaxWuDeferDays ? (int)report.DeferQualityUpdatesDays : null;
        WuTargetReleaseVersion = Truncate(report.TargetReleaseVersion?.Trim(), MaxWuTextLength);
        WuNoAutoUpdate = report.NoAutoUpdate;
        WuPauseQualityUpdates = report.PauseQualityUpdates;
        WuPauseFeatureUpdates = report.PauseFeatureUpdates;

        if (report.Scan is { } scan)
        {
            WuScanAtUtc = scan.ScannedAtUtc;
            WuScanResultCode = scan.ResultCode;
            WuScanUpdatesFound = scan.UpdatesFound is >= 0 and <= MaxWuUpdatesFound ? scan.UpdatesFound : null;
            WuLastDetectUtc = scan.LastDetectUtc;
        }
    }

    /// <summary>Records whether the host says its signed-in user has a tray running. Null means it had nothing to
    /// say, or is an agent that does not report it, and leaves the last answer alone — see <see cref="TrayRunning"/>.</summary>
    /// <summary>A vendor's definite answer: <paramref name="endsUtc"/> from <paramref name="source"/>, or, with both
    /// null, that no vendor asked recognised this serial.</summary>
    public void RecordWarranty(string? source, DateTimeOffset? endsUtc, DateTimeOffset checkedUtc)
    {
        if ((source is null) != (endsUtc is null))
        {
            throw new DomainException("A warranty found names its vendor and its end date; one not found names neither.");
        }

        WarrantySource = source;
        WarrantyEndsUtc = endsUtc;
        WarrantyCheckedUtc = checkedUtc;
        MarkUpdated();
    }

    public void RecordTrayRunning(bool? trayRunning)
    {
        if (trayRunning is not null)
        {
            TrayRunning = trayRunning;
        }
    }

    /// <summary>Records what the agent detected this host to be. Null is an agent that does not report it (macOS, which
    /// is never a server, and every agent built before IP-1128) and keeps the stored role: falling back to
    /// <see cref="HostRole.EndUserDevice"/> would turn a server back into a laptop each time an old build checked in.</summary>
    public void RecordRole(bool? isServer)
    {
        if (isServer is { } server)
        {
            Role = server ? HostRole.Server : HostRole.EndUserDevice;
        }
    }

    /// <summary>
    /// Sets when this server may patch itself. Only a server has a mode: an end-user device is refused, because its
    /// patching is the end-user cycle's and nothing would read the mode. <see cref="ServerPatchMode.Window"/> needs a
    /// <paramref name="window"/>; the other modes ignore one and keep the window already saved. Returns whether anything
    /// changed, so an unchanged save leaves no event.
    /// </summary>
    public bool SetPatchMode(ServerPatchMode mode, ServerPatchWindow? window)
    {
        if (Role != HostRole.Server)
        {
            throw new DomainException("Only a server has a patch mode. This host is an end-user device.");
        }

        if (!Enum.IsDefined(mode))
        {
            throw new DomainException("That is not a patch mode.");
        }

        if (mode == ServerPatchMode.Window && window is null)
        {
            throw new DomainException("Maintenance window mode needs a window: a day, a start time, a length and a time zone.");
        }

        var changed = mode != PatchMode;
        PatchMode = mode;
        if (mode == ServerPatchMode.Window && window != PatchWindow)
        {
            PatchWindowDay = window!.Day;
            PatchWindowStart = window.Start;
            PatchWindowHours = window.Hours;
            PatchWindowTimeZone = window.TimeZone;
            changed = true;
        }

        if (changed)
        {
            MarkUpdated();
        }

        return changed;
    }

    /// <summary>
    /// Do now: the server patches, and restarts if it needs to, at its next check-in. Only in
    /// <see cref="ServerPatchMode.Window"/> or <see cref="ServerPatchMode.Manual"/> (Anytime patches anyway), and not in
    /// maintenance mode, which holds everything; refused there for the reason Patch now is, so a press is not kept to fire
    /// unseen when maintenance ends. Pressing it again while one is pending moves the request to now.
    /// </summary>
    public void RequestPatchRun(DateTimeOffset now)
    {
        if (Role != HostRole.Server)
        {
            throw new DomainException("Do now is for servers. This host is an end-user device.");
        }

        if (PatchMode == ServerPatchMode.Anytime)
        {
            throw new DomainException("This server is in Anytime mode: it patches at its next check-in without Do now.");
        }

        if (IsInMaintenance(now))
        {
            throw new DomainException("This server is in maintenance mode. End maintenance mode first.");
        }

        PatchRunRequestedUtc = now;
        MarkUpdated();
    }

    /// <summary>How far ahead of the server's clock a reported finish may be before it is ignored as a wrong agent clock.</summary>
    public static readonly TimeSpan MaxServerRunClockSkew = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Records the finish time of a server patch run the agent reports on its check-in (IP-1131). Null is an agent that has
    /// not run one, or does not report it, and changes nothing. Only a later time moves it, and one well in the future is
    /// ignored: a finish past the next Do now would clear that Do now before it ran. A finish after the pending Do now's
    /// request clears it (<see cref="PatchRunPending"/>).
    /// </summary>
    public void RecordServerRunFinished(DateTimeOffset? finishedUtc, DateTimeOffset now)
    {
        if (finishedUtc is not { } finished || finished > now + MaxServerRunClockSkew)
        {
            return;
        }

        if (LastServerRunFinishedUtc is null || finished > LastServerRunFinishedUtc)
        {
            LastServerRunFinishedUtc = finished;
        }
    }

    /// <summary>
    /// Records the boot time the agent reports on its check-in (IP-1131). Null (macOS, an older agent, a read that failed)
    /// keeps what is stored. A boot after <paramref name="now"/>, beyond <see cref="MaxServerRunClockSkew"/>, is a wrong
    /// agent clock and is ignored rather than shown as negative uptime. An earlier time than the stored one is taken too:
    /// Windows works the boot out from its clock, so a clock corrected backwards moves it back.
    /// </summary>
    public void RecordLastBoot(DateTimeOffset? bootedUtc, DateTimeOffset now)
    {
        if (bootedUtc is { } booted && booted <= now + MaxServerRunClockSkew)
        {
            LastBootUtc = booted;
        }
    }

    /// <summary>Records the running kernel the Linux agent reports (IP-1340). Null or blank keeps what is stored; an over-long
    /// value is ignored rather than refused, because it rides on the check-in, which must never fail over it.</summary>
    public void RecordRunningKernel(string? runningKernel)
    {
        var trimmed = runningKernel?.Trim();
        if (!string.IsNullOrEmpty(trimmed) && trimmed.Length <= MaxRunningKernelLength)
        {
            RunningKernel = trimmed;
        }
    }

    /// <summary>Records the agent's disk-encryption report. Null (an older agent) keeps the last answer, and a word
    /// outside <see cref="DiskEncryptionStates"/> is ignored rather than refused: it rides on the check-in, which must
    /// never fail over it, and a newer agent's fifth word should leave an older server as it was.
    /// <para><c>on</c>, <c>off</c> and <c>suspended</c> are stored with <paramref name="now"/> as
    /// <see cref="DiskEncryptionReadUtc"/>. <c>unknown</c> ("could not tell") does not erase a recent definite answer:
    /// it is held for <see cref="DiskEncryptionUnknownGrace"/> (7 days) from the last definite report, then recorded
    /// (IP-1189). Why: the Windows agent's BitLocker read overruns its 60 s budget now and then on slow PCs and says
    /// <c>unknown</c> for it, which flipped encrypted PCs to unknown between check-ins. Why bounded: clients/CLAUDE.md
    /// ("Disk encryption") forbids a machine nobody can read any more from going on showing its last <c>on</c>.
    /// A definite state with no read time (every host from before the column existed) takes <c>unknown</c> at once.</para></summary>
    public void RecordDiskEncryption(string? state, DateTimeOffset now)
    {
        if (state is null || !DiskEncryptionStates.Contains(state))
        {
            return;
        }

        if (state == "unknown")
        {
            var definite = DiskEncryption is "on" or "off" or "suspended";
            if (definite && DiskEncryptionReadUtc is { } read && now - read <= DiskEncryptionUnknownGrace)
            {
                return;
            }

            DiskEncryption = state;
            return;
        }

        DiskEncryption = state;
        DiskEncryptionReadUtc = now;
    }

    /// <summary>
    /// Keeps the Windows agent's servicing report. Null (an agent that predates it, or any other platform) keeps
    /// what is there. One longer than the column is ignored rather than refused, for the reason
    /// <see cref="RecordRestartState"/> gives: it must never fail the check-in that carries it. The agent keeps
    /// every value short, so this is a guard against a bug, not something a real host hits.
    /// </summary>
    public void RecordWindowsUpdateState(string? json)
    {
        if (!string.IsNullOrWhiteSpace(json) && json.Length <= MaxWindowsUpdateStateLength)
        {
            WindowsUpdateStateJson = json;
        }
    }

    /// <summary>
    /// Keeps the Windows agent's hardware inventory, replacing the one held whole and stamping when it arrived. Null (an
    /// agent that predates it, any other platform, or a check-in that had nothing new to send) keeps what is held, as
    /// does one longer than <see cref="MaxHardwareInventoryLength"/>, which is ignored rather than refused for
    /// <see cref="RecordWindowsUpdateState"/>'s reason.
    /// </summary>
    public void RecordHardwareInventory(string? json, DateTimeOffset at)
    {
        if (!string.IsNullOrWhiteSpace(json) && json.Length <= MaxHardwareInventoryLength)
        {
            HardwareInventoryJson = json;
            HardwareInventoryReportedUtc = at;
        }
    }

    /// <summary>
    /// Cuts a display string reported on the check-in to its column width. This is the only length
    /// check those strings get — the validators deliberately do not refuse a long one, because
    /// refusing it refused the whole check-in — so it never leaves half of a surrogate pair at the end.
    /// </summary>
    private static string? Truncate(string? value, int maxLength)
    {
        if (value is null || value.Length <= maxLength)
        {
            return value;
        }

        var length = char.IsHighSurrogate(value[maxLength - 1]) ? maxLength - 1 : maxLength;
        return value[..length];
    }

    /// <summary>
    /// Records that a pending macOS update was just successfully installed — clears the pending
    /// flag and target version immediately, the same way a definitive "nothing pending" from
    /// <see cref="Reregister"/> does, rather than leaving them stale until this host's next
    /// check-in re-derives them from a fresh <c>softwareupdate -l</c> run.
    /// </summary>
    public void RecordOperatingSystemPatched()
    {
        NoteUpdateAvailable(false);
        OperatingSystemLatestVersion = null;
        RecordHeartbeat(HostStatus.Online);
    }

    /// <summary>
    /// An admin has asked for this host to be removed: hides it from the hosts list immediately
    /// (<see cref="DeletedAtUtc"/>) and flags it so the next check-in's response instructs the
    /// agent to uninstall itself completely — see <see cref="RemovalRequested"/>. Idempotent, so
    /// clicking remove twice (or a slow double-submit) is harmless.
    /// </summary>
    public void RequestRemoval()
    {
        if (DeletedAtUtc is not null)
        {
            return;
        }

        RemovalRequested = true;
        DeletedAtUtc = DateTimeOffset.UtcNow;
        MarkUpdated();
    }
}
