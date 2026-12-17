using Kintsugi.Domain.Common;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// One row per host: the last local-administrator report the agent sent (IP-1272), and when the server wants the next
/// rotation. Never a password: those are <see cref="LocalAdminPassword"/>, and only as ciphertext.
/// </summary>
public class HostLocalAdmin : BaseEntity
{
    public const int MaxTokenLength = 80;
    public const int MaxAccountLength = 20;
    public const int MaxErrorLength = 500;
    public const int MaxListEntries = 50;

    public Guid HostId { get; private set; }

    /// <summary>Whether the agent found the host a workstation. A server or domain controller reports false.</summary>
    public bool Eligible { get; private set; }

    /// <summary>A short token: <c>ok</c>, <c>not-eligible</c>, <c>policy-invalid</c>, <c>conflict:&lt;reason&gt;</c>,
    /// <c>error</c> and so on. Free text never goes here.</summary>
    public string State { get; private set; } = "unknown";

    public string Account { get; private set; } = string.Empty;

    public DateTimeOffset? LastRotatedUtc { get; private set; }

    /// <summary>How the agent proved the new password works: <c>logon</c> (Windows) or <c>shadow</c> (Linux), or empty.</summary>
    public string Proof { get; private set; } = string.Empty;

    /// <summary>Windows only: whether the sign-in screen offers a local account (<c>Laps.ps1</c>'s tokens). <c>n/a</c> elsewhere.</summary>
    public string ConsolePath { get; private set; } = string.Empty;

    /// <summary>The enabled local administrators found on the host.</summary>
    public List<string> LocalAdmins { get; private set; } = [];

    /// <summary>Legacy shared administrator names the agent found (the retire list's members that exist).</summary>
    public List<string> LegacyPresent { get; private set; } = [];

    /// <summary>When the next rotation is wanted, if earlier than the interval says: set by Rotate now and by a reveal.</summary>
    public DateTimeOffset? RotateDueUtc { get; private set; }

    public DateTimeOffset? LastReportUtc { get; private set; }

    public string? LastError { get; private set; }

    /// <summary>The generation of the <see cref="LocalAdminPasswordStatus.Current"/> row, echoed to the agent so its
    /// retire gate can compare it with what it set last.</summary>
    public Guid? ConfirmedGenerationId { get; private set; }

    private HostLocalAdmin()
    {
    }

    public static HostLocalAdmin For(Guid hostId) => new() { HostId = hostId };

    public void Report(
        bool eligible, string state, string account, DateTimeOffset? lastRotatedUtc, string proof, string consolePath,
        IEnumerable<string> localAdmins, IEnumerable<string> legacyPresent, string? error, DateTimeOffset now)
    {
        Eligible = eligible;
        State = Clip(state, MaxTokenLength);
        Account = Clip(account, MaxAccountLength);
        // The agent's clock is not trusted to be ahead of ours.
        LastRotatedUtc = lastRotatedUtc is { } t && t > now ? now : lastRotatedUtc ?? LastRotatedUtc;
        Proof = Clip(proof, MaxTokenLength);
        ConsolePath = Clip(consolePath, MaxTokenLength);
        LocalAdmins = localAdmins.Take(MaxListEntries).Select(n => Clip(n, 64)).ToList();
        LegacyPresent = legacyPresent.Take(MaxListEntries).Select(n => Clip(n, 64)).ToList();
        LastError = string.IsNullOrWhiteSpace(error) ? null : Clip(error, MaxErrorLength);
        LastReportUtc = now;
        MarkUpdated();
    }

    /// <summary>A generation was confirmed: it is the rotation, so a due time that has passed is met.</summary>
    public void Confirmed(Guid generationId, DateTimeOffset now)
    {
        ConfirmedGenerationId = generationId;
        LastRotatedUtc = now;
        if (RotateDueUtc is { } due && due <= now)
        {
            RotateDueUtc = null;
        }

        MarkUpdated();
    }

    /// <summary>Asks for a rotation at the next check-in at or after <paramref name="due"/>, never later than an earlier ask.</summary>
    public void RequestRotation(DateTimeOffset due)
    {
        RotateDueUtc = RotateDueUtc is { } existing && existing < due ? existing : due;
        MarkUpdated();
    }

    /// <summary>Rotate now: due immediately, whatever was asked before.</summary>
    public void RequestRotationNow(DateTimeOffset now)
    {
        RotateDueUtc = now;
        MarkUpdated();
    }

    public bool RotateNow(DateTimeOffset now) => RotateDueUtc is { } due && due <= now;

    /// <summary>The next rotation the server expects: the asked-for time, or the interval after the last one.</summary>
    public DateTimeOffset? NextRotationUtc(int rotateAfterDays) =>
        RotateDueUtc is { } due
            ? (LastRotatedUtc is { } last && last.AddDays(rotateAfterDays) < due ? last.AddDays(rotateAfterDays) : due)
            : LastRotatedUtc?.AddDays(rotateAfterDays);

    /// <summary>Overdue: last rotation older than the interval plus 3 days, or no report for 7 days.</summary>
    public bool IsOverdue(int rotateAfterDays, DateTimeOffset now) =>
        (LastReportUtc is { } report && now - report > TimeSpan.FromDays(7))
        || (LastRotatedUtc is { } last && now - last > TimeSpan.FromDays(rotateAfterDays + 3));

    private static string Clip(string value, int max) => value.Length > max ? value[..max] : value;
}
