using System.Text;
using Kintsugi.Domain.Common;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// A Wi-Fi network Kintsugi keeps on Windows, macOS and Linux devices: the SSID, its security and passphrase, whether it is
/// hidden, which platforms and devices get it, and the networks to forget once it has been joined. Each agent fetches the
/// networks it is served at its hourly check-in (<c>GET /api/wifi-networks</c>) and writes, adopts or corrects the profile.
/// See "Wi-Fi networks" in <c>src/CLAUDE.md</c>.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Everything the agent acts on is signed, and nothing else is.</strong> <see cref="Signature"/> covers
/// <see cref="CanonicalText"/> (id, revision, SSID, security, passphrase, hidden flag and the networks it replaces), made when
/// an administrator saves. A database edit therefore cannot plant a rogue SSID or key on the fleet. The platform flags,
/// <see cref="Everyone"/> and the pilot list are not signed: the worst an edit there does is put an approved network on
/// another device.
/// </para>
/// <para>
/// <strong>The field rules are the trust boundary for each agent's native code</strong> (netsh-free WLAN API on Windows,
/// <c>networksetup</c> on macOS, <c>nmcli</c> on Linux), and every agent checks them again; keep all four ends in step.
/// </para>
/// <para>
/// <strong>The passphrase is a plaintext column</strong>, as <c>ScriptSecret</c> is: the database is not a secret store here.
/// It is write-only on the admin API, reaches only an agent's own fetch over mutual TLS, and is never logged.
/// </para>
/// </remarks>
public class WifiNetwork : BaseEntity
{
    public const int MaxSsidBytes = 32;
    public const int MinPassphraseLength = 8;
    public const int MaxPassphraseLength = 63;
    public const int MaxReplaces = 20;
    public const int MaxAssignedHosts = 500;

    public string Ssid { get; private set; } = default!;

    public WifiSecurity Security { get; private set; }

    /// <summary>The WPA passphrase: 8–63 printable ASCII characters. Never returned by the admin API.</summary>
    public string Passphrase { get; private set; } = default!;

    /// <summary>Whether the network does not broadcast its name, so a device has to probe for it.</summary>
    public bool Hidden { get; private set; }

    public bool Windows { get; private set; }

    public bool MacOs { get; private set; }

    public bool Linux { get; private set; }

    /// <summary>Whether every eligible device gets it. Off, only <see cref="AssignedHostIds"/> do: the pilot list.</summary>
    public bool Everyone { get; private set; }

    /// <summary>The pilot list, by host id so a rename does not drop one. At most <see cref="MaxAssignedHosts"/>.</summary>
    public List<Guid> AssignedHostIds { get; private set; } = new();

    /// <summary>SSIDs a device forgets once it has joined this network. Sorted ordinally.</summary>
    public List<string> Replaces { get; private set; } = new();

    /// <summary>1 on create, and one higher on every save that changes the SSID, security, passphrase, hidden flag or
    /// <see cref="Replaces"/>. An agent rewrites a profile only when this moves.</summary>
    public int Revision { get; private set; } = 1;

    /// <summary>The server's signature over <see cref="CanonicalText"/>, set on every save.</summary>
    public string? Signature { get; private set; }

    public string? CreatedBy { get; private set; }

    public string? UpdatedBy { get; private set; }

    private WifiNetwork()
    {
    }

    public static WifiNetwork Create(
        string ssid,
        WifiSecurity security,
        string? passphrase,
        bool hidden,
        bool windows,
        bool macOs,
        bool linux,
        bool everyone,
        IEnumerable<Guid> assignedHostIds,
        IEnumerable<string> replaces,
        string? createdBy)
    {
        if (string.IsNullOrEmpty(passphrase))
        {
            throw new DomainException("A new network needs a passphrase.");
        }

        var network = new WifiNetwork { CreatedBy = createdBy };
        network.Apply(ssid, security, passphrase, hidden, windows, macOs, linux, everyone, assignedHostIds, replaces);
        return network;
    }

    /// <summary>Changes everything an administrator can change. A null or empty <paramref name="passphrase"/> keeps the
    /// stored one. Raises <see cref="Revision"/> by one when something the agent writes changes. The caller re-signs.</summary>
    public void Update(
        string ssid,
        WifiSecurity security,
        string? passphrase,
        bool hidden,
        bool windows,
        bool macOs,
        bool linux,
        bool everyone,
        IEnumerable<Guid> assignedHostIds,
        IEnumerable<string> replaces,
        string? updatedBy)
    {
        var before = (Ssid, Security, Passphrase, Hidden, Replaces: string.Join('\n', Replaces.OrderBy(r => r, StringComparer.Ordinal)));
        Apply(ssid, security, string.IsNullOrEmpty(passphrase) ? Passphrase : passphrase, hidden, windows, macOs, linux, everyone, assignedHostIds, replaces);
        var after = (Ssid, Security, Passphrase, Hidden, Replaces: string.Join('\n', Replaces.OrderBy(r => r, StringComparer.Ordinal)));
        if (before != after)
        {
            Revision++;
        }

        UpdatedBy = updatedBy;
        MarkUpdated();
    }

    public void SetSignature(string? signature)
    {
        Signature = signature;
    }

    /// <summary>The text <see cref="Signature"/> covers.</summary>
    public string CanonicalText() => CanonicalTextFor(Id, Revision, Ssid, Security, Passphrase, Hidden, Replaces);

    /// <summary>
    /// The exact text a network's signature covers, which every agent rebuilds byte for byte
    /// (<c>the_signed_text_is_the_servers</c> in each). <c>WifiNetworkTests.TheSignedTextIsFixed</c> pins the same vector, so
    /// a change on one side alone makes every agent refuse every network. Lines joined by LF, no trailing newline; the
    /// replaced SSIDs sort ordinally, one per line, and there are no lines at all when there are none.
    /// </summary>
    public static string CanonicalTextFor(
        Guid id, int revision, string ssid, WifiSecurity security, string passphrase, bool hidden, IEnumerable<string> replaces)
    {
        var lines = new List<string>
        {
            "kintsugi-wifi-v1",
            id.ToString(),
            revision.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ssid,
            security.ToString(),
            passphrase,
            hidden ? "hidden" : "broadcast"
        };
        lines.AddRange(replaces.OrderBy(r => r, StringComparer.Ordinal));
        return string.Join("\n", lines);
    }

    /// <summary>Throws <see cref="DomainException"/> unless <paramref name="ssid"/> follows the SSID rules.</summary>
    public static void ValidateSsid(string ssid, string what = "The network name")
    {
        if (string.IsNullOrEmpty(ssid))
        {
            throw new DomainException($"{what} cannot be empty.");
        }

        if (Encoding.UTF8.GetByteCount(ssid) > MaxSsidBytes)
        {
            throw new DomainException($"{what} '{ssid}' is longer than {MaxSsidBytes} bytes of UTF-8 (accented and non-Latin characters take more than one).");
        }

        if (ssid.Any(char.IsControl))
        {
            throw new DomainException($"{what} cannot contain control characters.");
        }

        if (ssid[0] == ' ' || ssid[^1] == ' ')
        {
            throw new DomainException($"{what} '{ssid}' cannot start or end with a space.");
        }

        if (ssid[0] == '-')
        {
            throw new DomainException($"{what} '{ssid}' cannot start with '-'.");
        }
    }

    private void Apply(
        string ssid,
        WifiSecurity security,
        string passphrase,
        bool hidden,
        bool windows,
        bool macOs,
        bool linux,
        bool everyone,
        IEnumerable<Guid> assignedHostIds,
        IEnumerable<string> replaces)
    {
        ssid ??= string.Empty;
        ValidateSsid(ssid);

        if (!Enum.IsDefined(security))
        {
            throw new DomainException($"'{security}' is not a security type Kintsugi manages.");
        }

        if (passphrase is null || passphrase.Length < MinPassphraseLength || passphrase.Length > MaxPassphraseLength)
        {
            throw new DomainException($"The password must be {MinPassphraseLength} to {MaxPassphraseLength} characters.");
        }

        if (passphrase.Any(c => c < ' ' || c > '~'))
        {
            throw new DomainException("The password can use only printable ASCII characters (letters, digits, punctuation and space).");
        }

        if (!windows && !macOs && !linux)
        {
            throw new DomainException("Pick at least one platform: Windows, macOS or Linux.");
        }

        var removes = (replaces ?? []).Distinct(StringComparer.Ordinal).ToList();
        foreach (var remove in removes)
        {
            ValidateSsid(remove, "A network to replace");
            if (string.Equals(remove, ssid, StringComparison.OrdinalIgnoreCase))
            {
                throw new DomainException("A network cannot replace itself.");
            }
        }

        if (removes.Count > MaxReplaces)
        {
            throw new DomainException($"A network can replace at most {MaxReplaces} others.");
        }

        var hosts = (assignedHostIds ?? []).Distinct().ToList();
        if (hosts.Count > MaxAssignedHosts)
        {
            throw new DomainException($"The pilot list can hold at most {MaxAssignedHosts} devices.");
        }

        Ssid = ssid;
        Security = security;
        Passphrase = passphrase;
        Hidden = hidden;
        Windows = windows;
        MacOs = macOs;
        Linux = linux;
        Everyone = everyone;
        AssignedHostIds = hosts;
        Replaces = removes.OrderBy(r => r, StringComparer.Ordinal).ToList();
    }
}
