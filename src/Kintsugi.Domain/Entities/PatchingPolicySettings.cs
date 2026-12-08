using System.Buffers.Binary;
using Kintsugi.Domain.Common;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// Singleton fleet-wide policy governing how often patching runs, and — when installing a patch
/// needs an application restart or a host reboot — how long that can be deferred and how many
/// times. The kintsugi-agent is expected to read this (via a future step) and enforce it locally
/// rather than the server pushing patches on a schedule itself.
/// </summary>
public class PatchingPolicySettings : BaseEntity
{
    /// <summary>How often the agent should apply patches — e.g. every 7 <see cref="IntervalUnit"/>.</summary>
    public int IntervalValue { get; private set; }
    public PatchingTimeUnit IntervalUnit { get; private set; }

    /// <summary>How long a single deferral lasts, when a restart/reboot is required and the user
    /// chooses to postpone it — e.g. 24 <see cref="DelayUnit"/>.</summary>
    public int DelayValue { get; private set; }
    public PatchingTimeUnit DelayUnit { get; private set; }

    /// <summary>How many times a restart/reboot can be deferred before the agent must force it
    /// through regardless. Zero means deferral isn't permitted at all.</summary>
    public int MaxDelayCount { get; private set; }

    /// <summary>Longest organisation name a popup will show. The Windows agent lays its popups out
    /// for a line of about this length beside the logo, so the bound is the popup's, not the database's.</summary>
    public const int MaxOrganisationNameLength = 80;

    /// <summary>Largest logo accepted, in bytes. Every agent fetches the policy on every check-in
    /// and the logo rides in that response as base64, so it is kept small enough not to matter.</summary>
    public const int MaxOrganisationLogoBytes = 64 * 1024;

    /// <summary>Widest and tallest logo accepted, in pixels. The Windows agent refuses to decode
    /// anything larger (<c>branding::MAX_LOGO_PIXELS_ACROSS</c>, clients/windows-agent/src/branding.rs),
    /// so a bigger one saved here would be left off every popup with nothing telling the admin.</summary>
    public const int MaxOrganisationLogoPixels = 1024;

    // The eight-byte signature every PNG file starts with (PNG spec, section 5.2).
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>Who the end-user popups say they are from, e.g. "Example Corp IT". Null means the
    /// agent falls back to its own generic wording. Read by the Windows agent from
    /// <c>GET /api/patching-policy</c> as <c>organisationName</c>.</summary>
    public string? OrganisationName { get; private set; }

    /// <summary>PNG shown beside <see cref="OrganisationName"/> on the popups, or null for none.
    /// Crosses the wire as a base64 string (<c>organisationLogoPng</c>) because that is how
    /// System.Text.Json writes a <c>byte[]</c>. Only PNG is accepted, so the agent needs exactly
    /// one decoder and never has to sniff what it was sent.</summary>
    public byte[]? OrganisationLogoPng { get; private set; }

    /// <summary>The newest Windows feature release (<c>"26H2"</c>) the Windows agent may install, from Windows Update's own
    /// feature upgrade, on a PC on an older one. Null is off: Kintsugi installs no feature upgrade, as before this existed.
    /// Read by the Windows agent from <c>GET /api/patching-policy</c> as <c>windowsTargetRelease</c> (<c>feature_update.rs</c>).
    /// A target, not a rollout: raising it is what moves the fleet to a new release, so it is never set by itself.</summary>
    public string? WindowsTargetRelease { get; private set; }

    /// <summary>Whether Kintsugi owns Windows Update's own policy on each Windows PC: the Windows agent sets
    /// <c>NoAutoUpdate</c> and <c>AUOptions</c> to 1, so Windows installs and restarts nothing by itself and Kintsugi's patch
    /// cycle and restart policy are the only things that do. These are the two values an RMM sets when it patches the OS
    /// itself (NinjaOne's "NinjaOne manages OS patches" sets exactly these), so while one is still installed the two agree.
    /// Off, the agent puts back only what it wrote. Read by the Windows agent from <c>GET /api/patching-policy</c> as
    /// <c>manageWindowsUpdate</c> (<c>windows_update_policy.rs</c>); never applied to Windows Server.</summary>
    public bool ManageWindowsUpdate { get; private set; }

    /// <summary>Whether the Windows agent frees space on the system drive by itself: after a check-in, when the drive has
    /// less than <see cref="WindowsDiskCleanupFreeSpaceGb"/> free or a Windows update repair waited for space, at most once a
    /// day (<c>disk_cleanup.rs</c>). Off by default. Only the automatic runs: an administrator's "Free up space now" on one
    /// host runs whatever this says, with the settings below. **The clean-up deletes stale user profiles and orphaned
    /// folders under <c>C:\Users</c>** unless the two switches below are off.</summary>
    public bool WindowsDiskCleanupEnabled { get; private set; }

    /// <summary>Below this much free space, in GB, the automatic clean-up runs. NinjaOne's script used 10.</summary>
    public int WindowsDiskCleanupFreeSpaceGb { get; private set; } = DefaultDiskCleanupFreeSpaceGb;

    /// <summary>Whether a local profile nobody has signed in to for <see cref="WindowsDiskCleanupProfileDays"/> is deleted,
    /// with its folder. Administrator accounts, built-in profiles, whoever is signed in and the newest profile are never.</summary>
    public bool WindowsDiskCleanupDeleteProfiles { get; private set; } = true;

    public int WindowsDiskCleanupProfileDays { get; private set; } = DefaultDiskCleanupProfileDays;

    /// <summary>Whether a folder under <c>C:\Users</c> that no profile owns is deleted.</summary>
    public bool WindowsDiskCleanupRemoveOrphanFolders { get; private set; } = true;

    /// <summary>Whether what each user has left in Downloads untouched for <see cref="WindowsDiskCleanupDownloadsDays"/> is
    /// deleted.</summary>
    public bool WindowsDiskCleanupDeleteOldDownloads { get; private set; } = true;

    public int WindowsDiskCleanupDownloadsDays { get; private set; } = DefaultDiskCleanupDownloadsDays;

    // The agent holds each number to these same limits again (`DiskCleanupPolicy::sanitised` in the Windows agent's
    // policy.rs) and falls back to the default outside them. Change both.
    public const int DefaultDiskCleanupFreeSpaceGb = 10;
    public const int MinDiskCleanupFreeSpaceGb = 1;
    public const int MaxDiskCleanupFreeSpaceGb = 500;
    public const int DefaultDiskCleanupProfileDays = 15;
    public const int DefaultDiskCleanupDownloadsDays = 30;
    /// <summary>A week at least, so a profile is never deleted while its owner is merely away for a few days.</summary>
    public const int MinDiskCleanupDays = 7;
    public const int MaxDiskCleanupDays = 3650;

    public static readonly string DiskCleanupFreeSpaceMessage =
        $"The free space must be between {MinDiskCleanupFreeSpaceGb} and {MaxDiskCleanupFreeSpaceGb} GB.";
    public static readonly string DiskCleanupDaysMessage =
        $"The number of days must be between {MinDiskCleanupDays} and {MaxDiskCleanupDays}.";

    /// <summary>The shape Microsoft names a feature release in: two digits of the year, then <c>H1</c> or <c>H2</c>.</summary>
    public const string WindowsReleaseMessage = "The Windows release must look like 26H2: two digits of the year, then H1 or H2.";

    private PatchingPolicySettings()
    {
    }

    public static PatchingPolicySettings Create(int intervalValue, PatchingTimeUnit intervalUnit, int delayValue, PatchingTimeUnit delayUnit, int maxDelayCount)
    {
        var settings = new PatchingPolicySettings();
        settings.Apply(intervalValue, intervalUnit, delayValue, delayUnit, maxDelayCount);
        return settings;
    }

    public void Update(int intervalValue, PatchingTimeUnit intervalUnit, int delayValue, PatchingTimeUnit delayUnit, int maxDelayCount)
    {
        Apply(intervalValue, intervalUnit, delayValue, delayUnit, maxDelayCount);
        MarkUpdated();
    }

    /// <summary>Sets what the end-user popups are branded with. Separate from <see cref="Update"/>
    /// because the branding is presentation, not policy: nothing about when or how patching runs
    /// depends on it. A blank name and an empty logo both mean "none".</summary>
    public void UpdateBranding(string? organisationName, byte[]? organisationLogoPng)
    {
        var name = string.IsNullOrWhiteSpace(organisationName) ? null : organisationName.Trim();
        if (name is { Length: > MaxOrganisationNameLength })
        {
            throw new DomainException($"Organisation name cannot be longer than {MaxOrganisationNameLength} characters.");
        }

        var logo = organisationLogoPng is { Length: > 0 } ? organisationLogoPng : null;
        if (logo is { Length: > MaxOrganisationLogoBytes })
        {
            throw new DomainException($"Organisation logo cannot be larger than {MaxOrganisationLogoBytes / 1024} KB.");
        }

        if (logo is not null && !IsPng(logo))
        {
            throw new DomainException("Organisation logo must be a PNG image.");
        }

        if (logo is not null && ExceedsLogoPixels(logo))
        {
            throw new DomainException(
                $"Organisation logo cannot be wider or taller than {MaxOrganisationLogoPixels} pixels.");
        }

        OrganisationName = name;
        OrganisationLogoPng = logo;
        MarkUpdated();
    }

    /// <summary>Sets <see cref="WindowsTargetRelease"/>. Blank clears it (feature upgrades off); anything else must be a
    /// release in Microsoft's spelling, stored upper case.</summary>
    public void SetWindowsTargetRelease(string? release)
    {
        var value = string.IsNullOrWhiteSpace(release) ? null : release.Trim().ToUpperInvariant();
        if (value is not null && !IsWindowsRelease(value))
        {
            throw new DomainException(WindowsReleaseMessage);
        }

        WindowsTargetRelease = value;
        MarkUpdated();
    }

    /// <summary>Sets <see cref="ManageWindowsUpdate"/>.</summary>
    public void SetManageWindowsUpdate(bool manage)
    {
        ManageWindowsUpdate = manage;
        MarkUpdated();
    }

    /// <summary>Sets the disk clean-up's switch and settings, all together, as the Patching Policy screen saves them.</summary>
    public void SetWindowsDiskCleanup(bool enabled, int freeSpaceGb, bool deleteProfiles, int profileDays, bool removeOrphanFolders,
        bool deleteOldDownloads, int downloadsDays)
    {
        if (!IsDiskCleanupFreeSpace(freeSpaceGb))
        {
            throw new DomainException(DiskCleanupFreeSpaceMessage);
        }

        if (!IsDiskCleanupDays(profileDays) || !IsDiskCleanupDays(downloadsDays))
        {
            throw new DomainException(DiskCleanupDaysMessage);
        }

        WindowsDiskCleanupEnabled = enabled;
        WindowsDiskCleanupFreeSpaceGb = freeSpaceGb;
        WindowsDiskCleanupDeleteProfiles = deleteProfiles;
        WindowsDiskCleanupProfileDays = profileDays;
        WindowsDiskCleanupRemoveOrphanFolders = removeOrphanFolders;
        WindowsDiskCleanupDeleteOldDownloads = deleteOldDownloads;
        WindowsDiskCleanupDownloadsDays = downloadsDays;
        MarkUpdated();
    }

    public static bool IsDiskCleanupFreeSpace(int gb) => gb is >= MinDiskCleanupFreeSpaceGb and <= MaxDiskCleanupFreeSpaceGb;

    public static bool IsDiskCleanupDays(int days) => days is >= MinDiskCleanupDays and <= MaxDiskCleanupDays;

    /// <summary>Whether <paramref name="release"/> is <c>YYH1</c> or <c>YYH2</c>, ignoring case and surrounding spaces. Public
    /// so the validator can say so under the field.</summary>
    public static bool IsWindowsRelease(string? release)
    {
        var value = release?.Trim();
        return value is { Length: 4 } && char.IsAsciiDigit(value[0]) && char.IsAsciiDigit(value[1])
            && (value[2] is 'H' or 'h') && (value[3] is '1' or '2');
    }

    /// <summary>True when <paramref name="bytes"/> starts with the PNG signature. Public so the
    /// command validator can reject a non-PNG as a field error before the domain sees it.</summary>
    public static bool IsPng(byte[] bytes) => bytes.AsSpan().StartsWith(PngSignature);

    /// <summary>True when the PNG's header declares a width or height over
    /// <see cref="MaxOrganisationLogoPixels"/>. IHDR is always the first chunk, so the width and
    /// height are the big-endian words at bytes 16 and 20. Bytes too short to hold a header are left
    /// to the other checks: the admin UI's preview already shows those as undisplayable.</summary>
    public static bool ExceedsLogoPixels(byte[] bytes) =>
        bytes.Length >= 24
        && bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8)
        && (BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16, 4)) > MaxOrganisationLogoPixels
            || BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20, 4)) > MaxOrganisationLogoPixels);

    private void Apply(int intervalValue, PatchingTimeUnit intervalUnit, int delayValue, PatchingTimeUnit delayUnit, int maxDelayCount)
    {
        if (intervalValue < 1)
        {
            throw new DomainException("Patching interval must be at least 1.");
        }

        if (delayValue < 1)
        {
            throw new DomainException("Delay length must be at least 1.");
        }

        if (maxDelayCount < 0)
        {
            throw new DomainException("Maximum number of delays cannot be negative.");
        }

        IntervalValue = intervalValue;
        IntervalUnit = intervalUnit;
        DelayValue = delayValue;
        DelayUnit = delayUnit;
        MaxDelayCount = maxDelayCount;
    }
}
