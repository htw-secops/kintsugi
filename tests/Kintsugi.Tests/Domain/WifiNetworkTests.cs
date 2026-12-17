using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Tests.Domain;

/// <summary>Every name and key here is made up: the repository is public.</summary>
public class WifiNetworkTests
{
    private const string Key = "correct horse battery";

    private static WifiNetwork Make(
        string ssid = "Example Corp Wi-Fi", string? passphrase = Key, IEnumerable<string>? replaces = null, bool windows = true,
        bool macOs = true, bool linux = true, WifiSecurity security = WifiSecurity.Wpa2Personal, bool hidden = false) =>
        WifiNetwork.Create(ssid, security, passphrase, hidden, windows, macOs, linux, false, [], replaces ?? [], "admin@example.com");

    [Fact]
    public void TheSignedTextIsFixed()
    {
        var id = Guid.Parse("6f1c2a9e-0000-4000-8000-000000000001");
        Assert.Equal(
            "kintsugi-wifi-v1\n6f1c2a9e-0000-4000-8000-000000000001\n3\nExample Corp Wi-Fi\nWpa2Wpa3Personal\ncorrect horse battery\nhidden\nExample Guest\nExample Old",
            WifiNetwork.CanonicalTextFor(id, 3, "Example Corp Wi-Fi", WifiSecurity.Wpa2Wpa3Personal, Key, true, ["Example Old", "Example Guest"]));
        Assert.Equal(
            "kintsugi-wifi-v1\n6f1c2a9e-0000-4000-8000-000000000001\n3\nExample Corp Wi-Fi\nWpa2Wpa3Personal\ncorrect horse battery\nbroadcast",
            WifiNetwork.CanonicalTextFor(id, 3, "Example Corp Wi-Fi", WifiSecurity.Wpa2Wpa3Personal, Key, false, []));
    }

    [Fact]
    public void CanonicalText_UsesTheEntitysOwnFieldsAndSortedReplaces()
    {
        var n = Make(replaces: ["b", "a"], security: WifiSecurity.Wpa3Personal, hidden: true);
        Assert.Equal(WifiNetwork.CanonicalTextFor(n.Id, 1, n.Ssid, WifiSecurity.Wpa3Personal, Key, true, ["a", "b"]), n.CanonicalText());
        Assert.Equal(["a", "b"], n.Replaces);
        Assert.Equal(1, n.Revision);
        Assert.False(n.Everyone);
    }

    [Fact]
    public void Ssid_AcceptsExactly32BytesAndRefusesMore()
    {
        Make(ssid: new string('a', 32));
        Make(ssid: new string('é', 16)); // 2 bytes each = 32
        Assert.Throws<DomainException>(() => Make(ssid: new string('é', 16) + "a"));
        Assert.Throws<DomainException>(() => Make(ssid: new string('a', 33)));
        Assert.Throws<DomainException>(() => Make(ssid: "日本語日本語日本語日本")); // 11 chars, 33 bytes
    }

    [Theory]
    [InlineData("")]
    [InlineData(" leading")]
    [InlineData("trailing ")]
    [InlineData("-dash")]
    [InlineData("tab\there")]
    [InlineData("new\nline")]
    public void Ssid_RefusesBadShapes(string ssid) => Assert.Throws<DomainException>(() => Make(ssid: ssid));

    [Fact]
    public void Ssid_AllowsAnInnerSpaceAndALaterDash() => Make(ssid: "My - Net");

    [Theory]
    [InlineData(7, false)]
    [InlineData(8, true)]
    [InlineData(63, true)]
    [InlineData(64, false)]
    public void Passphrase_LengthIs8To63(int length, bool ok)
    {
        var pass = new string('x', length);
        if (ok)
        {
            Make(passphrase: pass);
        }
        else
        {
            Assert.Throws<DomainException>(() => Make(passphrase: pass));
        }
    }

    [Fact]
    public void Passphrase_RefusesNonAsciiAndControlCharacters()
    {
        Assert.Throws<DomainException>(() => Make(passphrase: "pässword123"));
        Assert.Throws<DomainException>(() => Make(passphrase: "pass\tword123"));
        Make(passphrase: "has spaces ~!@#$ ok");
    }

    [Fact]
    public void Create_NeedsAPassphrase() => Assert.Throws<DomainException>(() => Make(passphrase: null));

    [Fact]
    public void NoPlatform_IsRefused() => Assert.Throws<DomainException>(() => Make(windows: false, macOs: false, linux: false));

    [Fact]
    public void Replaces_AtMost20_NotItself_EachAValidSsid()
    {
        Make(replaces: Enumerable.Range(0, 20).Select(i => "old" + i));
        Assert.Throws<DomainException>(() => Make(replaces: Enumerable.Range(0, 21).Select(i => "old" + i)));
        Assert.Throws<DomainException>(() => Make(ssid: "Example", replaces: ["EXAMPLE"]));
        Assert.Throws<DomainException>(() => Make(replaces: ["-bad"]));
        Assert.Throws<DomainException>(() => Make(replaces: [""]));
    }

    [Fact]
    public void PilotList_AtMost500()
    {
        var ids = Enumerable.Range(0, 501).Select(_ => Guid.NewGuid()).ToList();
        Assert.Throws<DomainException>(() => WifiNetwork.Create("Example", WifiSecurity.Wpa2Personal, Key, false, true, true, true, false, ids, [], null));
    }

    [Fact]
    public void Update_NullPassphraseKeepsTheStoredOne_AndBumpsNothing()
    {
        var n = Make();
        n.Update("Example Corp Wi-Fi", WifiSecurity.Wpa2Personal, null, false, true, true, true, false, [], [], "b");
        Assert.Equal(Key, n.Passphrase);
        Assert.Equal(1, n.Revision);
        Assert.Equal("b", n.UpdatedBy);
    }

    [Fact]
    public void Revision_RisesExactlyWhenASignedFieldChanges()
    {
        var n = Make(replaces: ["a", "b"]);
        void Save(string ssid = "Example Corp Wi-Fi", WifiSecurity security = WifiSecurity.Wpa2Personal, string? pass = null, bool hidden = false,
            string[]? replaces = null, bool windows = true, bool everyone = false, Guid[]? hosts = null) =>
            n.Update(ssid, security, pass, hidden, windows, true, true, everyone, hosts ?? [], replaces ?? ["a", "b"], "x");

        Save();
        Assert.Equal(1, n.Revision);
        Save(replaces: ["b", "a"]); // same set, different order
        Assert.Equal(1, n.Revision);
        Save(windows: false, everyone: true, hosts: [Guid.NewGuid()]); // unsigned fields
        Assert.Equal(1, n.Revision);

        Save(ssid: "Example Other");
        Assert.Equal(2, n.Revision);
        Save(ssid: "Example Other", security: WifiSecurity.Wpa3Personal);
        Assert.Equal(3, n.Revision);
        Save(ssid: "Example Other", security: WifiSecurity.Wpa3Personal, pass: "another passphrase");
        Assert.Equal(4, n.Revision);
        Save(ssid: "Example Other", security: WifiSecurity.Wpa3Personal, hidden: true);
        Assert.Equal(5, n.Revision);
        Save(ssid: "Example Other", security: WifiSecurity.Wpa3Personal, hidden: true, replaces: ["a"]);
        Assert.Equal(6, n.Revision);
        // Case-sensitive set comparison: a case change counts.
        Save(ssid: "Example Other", security: WifiSecurity.Wpa3Personal, hidden: true, replaces: ["A"]);
        Assert.Equal(7, n.Revision);
    }

    [Fact]
    public void Update_ThatIsRefused_ChangesNothing()
    {
        var n = Make();
        Assert.Throws<DomainException>(() => n.Update("-bad", WifiSecurity.Wpa3Personal, null, true, true, true, true, false, [], [], "x"));
        Assert.Equal("Example Corp Wi-Fi", n.Ssid);
        Assert.Equal(1, n.Revision);
    }

    [Fact]
    public void HostWifiState_JoinedTrueStamps_FalseAndNullLeaveIt()
    {
        var t0 = DateTimeOffset.UtcNow;
        var s = HostWifiState.Record(Guid.NewGuid(), Guid.NewGuid(), WifiInstallState.Installed, 2, true, "ok", t0);
        Assert.Equal(t0, s.LastJoinedUtc);
        Assert.Equal(2, s.LastJoinedRevision);

        s.Update(WifiInstallState.Installed, 3, false, "x", t0.AddHours(1));
        Assert.Equal(t0, s.LastJoinedUtc);
        Assert.Equal(2, s.LastJoinedRevision);
        s.Update(WifiInstallState.Installed, 3, null, "x", t0.AddHours(2));
        Assert.Equal(2, s.LastJoinedRevision);
        s.Update(WifiInstallState.Installed, 3, true, "x", t0.AddHours(3));
        Assert.Equal(3, s.LastJoinedRevision);
    }

    [Fact]
    public void HostWifiState_DetailIsCutTo1000()
    {
        var s = HostWifiState.Record(Guid.NewGuid(), Guid.NewGuid(), WifiInstallState.Failed, 1, null, new string('d', 5000), DateTimeOffset.UtcNow);
        Assert.Equal(1000, s.Detail!.Length);
        Assert.Null(s.LastJoinedUtc);
    }
}
