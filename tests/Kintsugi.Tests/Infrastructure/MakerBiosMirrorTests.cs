using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.MakerBios;
using Kintsugi.Infrastructure.Firmware;

namespace Kintsugi.Tests.Infrastructure;

/// <summary>
/// HP's BIOS is offered to an agent only as HP's own catalog describes it: from HP's hosts, hashing to HP's SHA-256, the
/// newest release and at least 14 days old, and signed by this server only after the bytes checked out. Against a fake
/// HP, not a live one.
/// </summary>
public class MakerBiosMirrorTests : IDisposable
{
    private const string Url = "https://ftp.hp.com/pub/softpaq/sp174001-174500/sp174391.exe";
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 4, 0, 0, TimeSpan.Zero);
    private static readonly byte[] SoftPaq = Encoding.ASCII.GetBytes("not really a SoftPaq, but bytes with a known hash");
    private static readonly string SoftPaqSha = Convert.ToHexString(SHA256.HashData(SoftPaq)).ToLowerInvariant();

    private readonly string _root = Path.Combine(Path.GetTempPath(), "kintsugi-maker-bios-" + Guid.NewGuid().ToString("N"));
    private readonly Mock<IFirmwareCatalog> _catalog = new();
    private readonly List<Uri> _fetched = [];
    private Func<HttpRequestMessage, HttpResponseMessage> _hp = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(SoftPaq) };

    public MakerBiosMirrorTests()
    {
        Catalog("01.05.04", new FirmwarePackage("HP", "8DEA", "01.05.04", new DateOnly(2026, 8, 18), Url, SoftPaqSha, SoftPaq.Length, "sp174391"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private void Catalog(string latest, FirmwarePackage? package)
    {
        _catalog.Setup(c => c.GetLatestBiosAsync(It.IsAny<string?>(), "8DEA", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FirmwareRelease(latest, new DateOnly(2026, 8, 13), "HP"));
        _catalog.Setup(c => c.GetBiosPackageAsync(It.IsAny<string?>(), "8DEA", It.IsAny<CancellationToken>())).ReturnsAsync(package);
    }

    private MakerBiosMirror Mirror()
    {
        var signing = new Mock<IArtifactSigningService>();
        signing.Setup(s => s.Sign(It.IsAny<string>())).Returns<string>(content => "signed:" + content);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AgentPackages:Directory"] = _root })
            .Build();
        var http = new HttpClient(new Handler(request =>
        {
            _fetched.Add(request.RequestUri!);
            return _hp(request);
        }));
        return new MakerBiosMirror(http, _catalog.Object, signing.Object, configuration, NullLogger<MakerBiosMirror>.Instance);
    }

    private Task<MakerBiosReadiness> Prepare(MakerBiosMirror mirror, string manufacturer = "HP", string bios = "X72 Ver. 01.04.03", DateTimeOffset? now = null) =>
        mirror.PrepareAsync(manufacturer, "8DEA", bios, now ?? Now, CancellationToken.None);

    /// <summary>Pinned on both ends: the Windows agent's <c>maker_bios</c> tests hold the same text.</summary>
    [Fact]
    public void TheSignedTextIsFixed() =>
        Assert.Equal(
            "kintsugi-maker-bios-v1\nHP\n8DEA\n01.05.04\n" + new string('a', 64),
            MakerBiosRules.CanonicalText("HP", "8DEA", "01.05.04", new string('a', 64)));

    [Theory]
    [InlineData("http://ftp.hp.com/pub/softpaq/sp1.exe")]
    [InlineData("https://ftp.hp.com:8443/pub/softpaq/sp1.exe")]
    [InlineData("https://user@ftp.hp.com/pub/softpaq/sp1.exe")]
    [InlineData("https://ftp.hp.com.example.com/sp1.exe")]
    [InlineData("https://169.254.169.254/computeMetadata/v1/")]
    public void OnlyHpsOwnHostsOverHttpsAreFetched(string url) => Assert.False(MakerBiosRules.IsAllowed(new Uri(url)));

    [Fact]
    public void HpsReferenceCatalogGivesTheNewestBiosSoftPaq()
    {
        var xml = """
            <ImagePal><Solutions>
              <UpdateInfo><Id>sp174813</Id><Category>Dock - Firmware and Driver</Category><Version>9.9.9.9</Version>
                <Url>ftp.hp.com/pub/softpaq/sp174501-175000/sp174813.exe</Url><SHA256>078FAB2104FB08107EC1D5F0B08A823AEA034D4CE028A822950D2164193CD282</SHA256><Size>9422088</Size></UpdateInfo>
              <UpdateInfo><Id>sp172942</Id><Category>BIOS - System Firmware</Category><Version>01.04.03</Version>
                <Url>ftp.hp.com/pub/softpaq/sp172501-173000/sp172942.exe</Url><SHA256>33A4183633D739AFB27C185C90DDEA28006D74E844E0E4835730D8EE0300F123</SHA256><Size>33470512</Size><DateReleased>2026-05-15</DateReleased></UpdateInfo>
              <UpdateInfo><Id>sp174391</Id><Category>BIOS - System Firmware</Category><Version>01.05.04</Version>
                <Url>ftp.hp.com/pub/softpaq/sp174001-174500/sp174391.exe</Url><SHA256>06B06B0B087BF4AF89794830FFFA927005E12D3EB4F0DF5B4C0FF7D4F71CF24A</SHA256><Size>33584704</Size><DateReleased>2026-08-18</DateReleased></UpdateInfo>
              <UpdateInfo><Id>sp999999</Id><Category>BIOS - System Firmware</Category><Version>01.99.99</Version>
                <Url>ftp.hp.com/pub/softpaq/sp999999.exe</Url><SHA256>not a hash</SHA256><Size>1</Size></UpdateInfo>
            </Solutions></ImagePal>
            """;

        Assert.Equal(
            new FirmwarePackage("HP", "8DEA", "01.05.04", new DateOnly(2026, 8, 18), Url,
                "06b06b0b087bf4af89794830fffa927005e12d3eb4f0df5b4c0ff7d4f71cf24a", 33584704, "sp174391"),
            FirmwareCatalogParsers.HpBiosPackage(xml, "8DEA"));
    }

    [Fact]
    public async Task ABehindHpIsDownloadedCheckedAndSigned_AndOfferedToAgents()
    {
        var mirror = Mirror();

        var ready = await Prepare(mirror);

        var package = Assert.IsType<MakerBiosPackage>(ready.Package);
        Assert.Equal("signed:" + MakerBiosRules.CanonicalText("HP", "8DEA", "01.05.04", SoftPaqSha), package.Signature);
        Assert.Equal(MakerBiosRules.FileName("HP", "8DEA", "01.05.04", SoftPaqSha), package.FileName);
        Assert.Equal(SoftPaq.Length, package.SizeBytes);
        Assert.Equal([new Uri(Url)], _fetched);
        Assert.Equal([package], await mirror.GetOfferedAsync(CancellationToken.None));
        await using (var file = await mirror.OpenFileAsync(package.FileName, CancellationToken.None))
        {
            Assert.NotNull(file);
        }

        // Asked again for another device on the same board: no second download.
        Assert.Equal(package, (await Prepare(Mirror())).Package);
        Assert.Single(_fetched);
    }

    [Theory]
    [InlineData("Dell Inc.", "X72 Ver. 01.04.03")]
    [InlineData("HP", "X72 Ver. 01.05.04")]
    [InlineData("HP", null)]
    public async Task NothingIsDownloadedForAnotherMaker_ACurrentBios_OrOneThatCannotBeJudged(string manufacturer, string? bios)
    {
        var ready = await Mirror().PrepareAsync(manufacturer, "8DEA", bios, Now, CancellationToken.None);

        Assert.Null(ready.Package);
        Assert.Empty(_fetched);
    }

    [Fact]
    public async Task ANewReleaseWaitsTwoWeeks()
    {
        var ready = await Prepare(Mirror(), now: new DateTimeOffset(2026, 8, 31, 0, 0, 0, TimeSpan.Zero));

        Assert.Null(ready.Package);
        Assert.Contains("waits 14 days", ready.Reason);
        Assert.Empty(_fetched);
        Assert.NotNull((await Prepare(Mirror(), now: new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero))).Package);
    }

    [Fact]
    public async Task AnOlderPackageIsNotGivenWhileTheNewestReleaseHasNone()
    {
        Catalog("01.06.01", new FirmwarePackage("HP", "8DEA", "01.05.04", new DateOnly(2026, 8, 18), Url, SoftPaqSha, SoftPaq.Length, "sp174391"));

        var ready = await Prepare(Mirror());

        Assert.Null(ready.Package);
        Assert.Contains("has no package yet", ready.Reason);
    }

    [Fact]
    public async Task BytesThatDoNotHashToHpsSha256AreNeitherSignedNorKept()
    {
        _hp = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.ASCII.GetBytes("tampered")) };
        var mirror = Mirror();

        var ready = await Prepare(mirror);

        Assert.Null(ready.Package);
        Assert.Contains("does not match the SHA-256", ready.Reason);
        Assert.Empty(await mirror.GetOfferedAsync(CancellationToken.None));
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "maker-bios")));
    }

    [Theory]
    [InlineData("https://downloads.example.com/sp174391.exe")]
    [InlineData("http://ftp.hp.com/pub/softpaq/sp174391.exe")]
    public async Task ARedirectOffHpsHostsIsNotFollowed(string to)
    {
        _hp = request => request.RequestUri!.Host == "ftp.hp.com" && request.RequestUri.Scheme == "https"
            ? new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri(to) } }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(SoftPaq) };

        var ready = await Prepare(Mirror());

        Assert.Null(ready.Package);
        Assert.Single(_fetched);
    }

    [Fact]
    public async Task ACatalogAddressOffHpsHostsIsNeverFetched()
    {
        Catalog("01.05.04", new FirmwarePackage("HP", "8DEA", "01.05.04", new DateOnly(2026, 8, 18), "https://metadata.google.internal/sp.exe", SoftPaqSha, 10, "sp174391"));

        Assert.Null((await Prepare(Mirror())).Package);
        Assert.Empty(_fetched);
    }

    [Fact]
    public async Task AReleaseHpWithdrawsStopsBeingOffered_AndANewerOneReplacesItsFile()
    {
        var mirror = Mirror();
        var first = (await Prepare(mirror)).Package!;

        Catalog("01.04.03", null);
        Assert.Empty(await mirror.GetOfferedAsync(CancellationToken.None));
        Assert.Null(await mirror.OpenFileAsync(first.FileName, CancellationToken.None));

        var newer = Encoding.ASCII.GetBytes("the next SoftPaq");
        var newerSha = Convert.ToHexString(SHA256.HashData(newer)).ToLowerInvariant();
        _hp = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(newer) };
        Catalog("01.06.01", new FirmwarePackage("HP", "8DEA", "01.06.01", new DateOnly(2026, 11, 1), Url, newerSha, newer.Length, "sp176000"));
        var second = (await Prepare(mirror, bios: "X72 Ver. 01.05.04")).Package!;

        Assert.Equal([second], await mirror.GetOfferedAsync(CancellationToken.None));
        Assert.Equal(
            [second.FileName, "packages.json"],
            Directory.GetFiles(Path.Combine(_root, "maker-bios")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
