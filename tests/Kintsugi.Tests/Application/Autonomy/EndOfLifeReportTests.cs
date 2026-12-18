using Kintsugi.Application.Autonomy;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Tests.Application.Autonomy;

public class EndOfLifeReportTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);

    private static EndOfLifeRelease R(string name, string label, string? eol, bool isEol = false) =>
        new(name, label, eol is null ? null : DateOnly.Parse(eol), isEol);

    private static EndOfLifeData Catalog() => new(new Dictionary<string, EndOfLifeProduct>
    {
        ["macos"] = new("Apple macOS", [R("26", "macOS 26 (Tahoe)", null), R("14", "macOS 14 (Sonoma)", "2026-09-14", true)]),
        ["ubuntu"] = new("Ubuntu", [R("24.04", "24.04 'Noble Numbat' (LTS)", "2029-05-31"), R("20.04", "20.04 (LTS)", "2025-05-31", true), R("26.10", "26.10", "2027-07-15")]),
        ["windows"] = new("Microsoft Windows", [R("11-24h2-w", "11 24H2 (W)", "2026-10-13", true), R("11-24h2-e", "11 24H2 (E)", "2027-10-12"), R("10-22h2", "10 22H2", "2025-10-14", true), R("11-25h2-w", "11 25H2 (W)", "2027-10-12")]),
        ["windows-server"] = new("Microsoft Windows Server", [R("2022", "Windows Server 2022 (LTSC)", "2031-10-14")]),
        ["rhel"] = new("Red Hat Enterprise Linux", [R("9", "9", "2032-05-31")]),
    }, Now.AddHours(-3));

    private static (string?, string?, string?) D(string? os, string? id = null, string? ver = null) => (os, id, ver);

    [Theory]
    [InlineData("macOS 14.5", null, null, "macos", "14")]
    [InlineData("Ubuntu 24.04.1 LTS", "ubuntu", "24.04", "ubuntu", "24.04")]
    [InlineData("Red Hat Enterprise Linux 9.4", "rhel", "9.4", "rhel", "9")]
    [InlineData("Windows 11 Pro 24H2 (26100)", null, "26100.9457", "windows", "11-24h2-w")]
    [InlineData("Windows 11 Enterprise 24H2 (26100)", null, "26100.1", "windows", "11-24h2-e")]
    [InlineData("Windows 10 Pro 22H2 (19045)", null, "19045.1", "windows", "10-22h2")]
    [InlineData("Windows Server 2022 Standard 21H2 (20348)", null, "20348.1", "windows-server", "2022")]
    public void Resolve_FindsTheProductAndTheReleaseToTry(string os, string? id, string? ver, string product, string firstOrLastCandidate)
    {
        var t = EndOfLifeReport.Resolve(os, id, ver);

        Assert.Equal(product, t.Product);
        Assert.Contains(firstOrLastCandidate, t.Candidates);
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("Plan 9", null, null)]
    [InlineData("Arch Linux", "arch", "rolling")]
    [InlineData("Ubuntu", "ubuntu", null)]
    [InlineData("Windows 11 Pro", null, "26100.1")]
    public void Resolve_SaysWhyWhenItCannot(string? os, string? id, string? ver)
    {
        var t = EndOfLifeReport.Resolve(os, id, ver);

        Assert.Null(t.Product);
        Assert.False(string.IsNullOrWhiteSpace(t.Reason));
    }

    [Fact]
    public void Build_SortsDevicesIntoEndedSoonSupportedAndUnknown()
    {
        var devices = new[]
        {
            D("macOS 14.5"), D("macOS 14.2"),                                // ended 2026-09-14
            D("macOS 26.1"),                                                // supported, no end date published
            D("Ubuntu 24.04", "ubuntu", "24.04"),                           // supported to 2029
            D("Ubuntu 20.04", "ubuntu", "20.04"),                           // ended
            D("Windows 11 Pro 24H2 (26100)", null, "26100.1"),              // ended 2026-10-13 (Home and Pro)
            D("Windows 11 Enterprise 24H2 (26100)", null, "26100.1"),       // supported to 2027
            D("Arch Linux", "arch", "rolling"),                             // unknown
            D(null),                                                        // unknown: nothing reported
        };

        var r = EndOfLifeReport.Build(Now, devices, Catalog());

        Assert.Equal(9, r.DevicesChecked);
        Assert.Equal(4, r.DevicesEndOfLife);
        Assert.Equal(0, r.DevicesEndingSoon);
        Assert.Equal(2, r.DevicesUnknown);
        Assert.Equal(Now.AddHours(-3), r.SourceFetchedUtc);
        Assert.Equal(["EndOfLife", "EndOfLife", "EndOfLife", "Unknown", "Unknown", "Supported", "Supported", "Supported"], r.Rows.Select(x => x.Status).Take(8));
        var mac = r.Rows.Single(x => x.OperatingSystem.Contains("macOS 14"));
        Assert.Equal(2, mac.Devices);
        Assert.Equal(new DateOnly(2026, 9, 14), mac.EndOfLife);
        Assert.Equal("No end date is published.", r.Rows.Single(x => x.OperatingSystem.Contains("macOS 26")).Note);
        Assert.Contains(r.Rows, x => x.OperatingSystem.Contains("11 24H2 (Home and Pro)"));
    }

    [Fact]
    public void Build_CallsARelease_EndsSoon_WhenItsEndIsWithinNinetyDays()
    {
        var r = EndOfLifeReport.Build(Now, [D("Windows 11 Pro 25H2 (26200)", null, "26200.1")], new EndOfLifeData(new Dictionary<string, EndOfLifeProduct>
        {
            ["windows"] = new("Microsoft Windows", [R("11-25h2-w", "11 25H2 (W)", "2027-03-10")]),
        }, Now));

        Assert.Equal(1, r.DevicesEndingSoon);
        Assert.Equal("EndsSoon", r.Rows.Single().Status);
    }

    [Fact]
    public void Build_NeverCallsADeviceSupported_WhenTheDatesCouldNotBeRead()
    {
        var r = EndOfLifeReport.Build(Now, [D("macOS 26.1"), D("Ubuntu 24.04", "ubuntu", "24.04")], new EndOfLifeData(new Dictionary<string, EndOfLifeProduct>(), null));

        Assert.Equal(2, r.DevicesUnknown);
        Assert.All(r.Rows, x => Assert.Equal("Unknown", x.Status));
        Assert.Null(r.SourceFetchedUtc);
    }

    [Fact]
    public void Build_IsUnknown_WhenTheSiteHasNoSuchRelease()
    {
        var r = EndOfLifeReport.Build(Now, [D("Ubuntu 19.10", "ubuntu", "19.10")], Catalog());

        Assert.Equal("Unknown", r.Rows.Single().Status);
        Assert.Contains("19.10", r.Rows.Single().Note);
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("plain", "plain")]
    [InlineData("a, b", "\"a, b\"")]
    [InlineData("=cmd|' /c calc'!A1", "'=cmd|' /c calc'!A1")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("two\nlines", "\"two\nlines\"")]
    public void Cell_QuotesAndNeutralises(string? input, string expected) => Assert.Equal(expected, EndOfLifeReport.Cell(input));

    [Fact]
    public void ToCsv_WritesAHeaderAndOneLinePerRow_AndNeutralisesWhatAHostReported()
    {
        var r = EndOfLifeReport.Build(Now, [D("=evil, 1"), D("macOS 14.5")], Catalog());

        var lines = EndOfLifeReport.ToCsv(r).TrimEnd('\n').Split('\n');

        Assert.Equal("operating_system,devices,status,end_of_life,note", lines[0]);
        Assert.Contains(lines, l => l.StartsWith("Apple macOS: macOS 14 (Sonoma),1,EndOfLife,2026-09-14,"));
        Assert.Contains(lines, l => l.StartsWith("\"'=evil, 1\",1,Unknown,,"));
    }
}
