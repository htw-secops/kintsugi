using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Moq;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.WindowsRepairMedia;
using Kintsugi.Infrastructure.WindowsRepairMedia;

namespace Kintsugi.Tests.Infrastructure;

/// <summary>
/// The Windows repair ISO is offered only as an administrator asked for it: from Microsoft's ISO hosts, signed when
/// asked, and only once the downloaded bytes hash to the SHA-256 they gave. Against a fake Microsoft, not a live one.
/// </summary>
public class WindowsRepairMediaMirrorTests : IDisposable
{
    private const string Link = "https://software.download.prss.microsoft.com/dbazure/Win11_26H2_EnglishInternational_x64.iso?t=abc&e=1&h=def";
    private static readonly byte[] Iso = Encoding.ASCII.GetBytes("not really an ISO, but bytes with a known hash");
    private static readonly string IsoSha = Convert.ToHexString(SHA256.HashData(Iso)).ToLowerInvariant();

    private readonly string _root = Path.Combine(Path.GetTempPath(), "kintsugi-windows-media-" + Guid.NewGuid().ToString("N"));
    private Func<HttpRequestMessage, HttpResponseMessage> _microsoft = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Iso) };
    private long? _free;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private WindowsRepairMediaMirror Mirror()
    {
        var signing = new Mock<IArtifactSigningService>();
        signing.Setup(s => s.Sign(It.IsAny<string>())).Returns<string>(content => "signed:" + content);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AgentPackages:Directory"] = _root })
            .Build();
        return new WindowsRepairMediaMirror(new HttpClient(new Handler(r => _microsoft(r))), signing.Object, configuration) { FreeSpace = _ => _free };
    }

    /// <summary>Pinned on both ends: the Windows agent's <c>repair_install</c> tests hold the same text.</summary>
    [Fact]
    public void TheSignedTextIsFixed()
    {
        Assert.Equal(
            "kintsugi-windows-media-v1\n" + new string('a', 64) + "\n26300\nen-GB",
            WindowsRepairMediaRules.CanonicalText(new string('a', 64), 26300, "en-GB"));
    }

    [Theory]
    [InlineData("http://software.download.prss.microsoft.com/x.iso")]
    [InlineData("https://software.download.prss.microsoft.com:8443/x.iso")]
    [InlineData("https://user@software.download.prss.microsoft.com/x.iso")]
    [InlineData("https://download.example.com/x.iso")]
    [InlineData("https://169.254.169.254/computeMetadata/v1/")]
    [InlineData("not a link")]
    public void ALinkOffMicrosoftsIsoHostsIsRefused(string link) =>
        Assert.Throws<ArgumentException>(() => WindowsRepairMediaRules.Normalise(link, IsoSha, 26300, "en-GB"));

    [Theory]
    [InlineData("abc", 26300, "en-GB")]
    [InlineData(null, 19045, "en-GB")]
    [InlineData(null, 26300, "English")]
    [InlineData(null, 26300, "en-gb")]
    public void AHashBuildOrLanguageOutOfShapeIsRefused(string? sha, int build, string language) =>
        Assert.Throws<ArgumentException>(() => WindowsRepairMediaRules.Normalise(Link, sha ?? IsoSha, build, language));

    [Fact]
    public async Task ARequestIsSignedWhenAskedAndDownloadedOnlyWhenItHashesToIt()
    {
        var mirror = Mirror();

        var job = await mirror.RequestAsync(Link, IsoSha.ToUpperInvariant(), 26300, " en-GB ", "Shane", CancellationToken.None);
        await mirror.ProcessQueuedAsync(CancellationToken.None);

        Assert.Equal("signed:" + WindowsRepairMediaRules.CanonicalText(IsoSha, 26300, "en-GB"), job.Signature);
        var status = await mirror.GetStatusAsync(CancellationToken.None);
        Assert.Null(status.Job);
        var medium = Assert.Single(status.Media);
        Assert.Equal((IsoSha, 26300, "en-GB", job.Signature, (long)Iso.Length, "Shane"),
            (medium.Sha256, medium.Build, medium.Language, medium.Signature, medium.SizeBytes, medium.RequestedBy));
        await using var served = await mirror.OpenFileAsync(medium.FileName, CancellationToken.None);
        Assert.NotNull(served);
        Assert.Null(await mirror.OpenFileAsync("windows-other.iso", CancellationToken.None));
        Assert.Empty(Directory.GetFiles(_root, "*.partial"));
    }

    [Fact]
    public async Task BytesThatDoNotHashToTheRequestFailAndOfferNothing()
    {
        var mirror = Mirror();
        await mirror.RequestAsync(Link, new string('0', 64), 26300, "en-GB", "Shane", CancellationToken.None);

        await mirror.ProcessQueuedAsync(CancellationToken.None);

        var status = await mirror.GetStatusAsync(CancellationToken.None);
        Assert.Empty(status.Media);
        Assert.Equal("Failed", status.Job!.State);
        Assert.Contains("does not match the SHA-256", status.Job.Error);
        Assert.Empty(Directory.GetFiles(_root, "*.iso*"));
    }

    [Fact]
    public async Task ARedirectIsFollowedOnlyToMicrosoftsIsoHosts()
    {
        _microsoft = r => r.RequestUri!.Host == "software.download.prss.microsoft.com"
            ? Redirect("https://software-static.download.prss.microsoft.com/x.iso")
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Iso) };
        var mirror = Mirror();
        await mirror.RequestAsync(Link, IsoSha, 26300, "en-GB", "Shane", CancellationToken.None);
        await mirror.ProcessQueuedAsync(CancellationToken.None);
        Assert.Single((await mirror.GetStatusAsync(CancellationToken.None)).Media);

        _microsoft = _ => Redirect("https://evil.example.com/x.iso");
        await mirror.RequestAsync(Link, IsoSha, 26300, "en-US", "Shane", CancellationToken.None);
        await mirror.ProcessQueuedAsync(CancellationToken.None);
        var status = await mirror.GetStatusAsync(CancellationToken.None);
        Assert.Equal("Failed", status.Job!.State);
        Assert.Contains("evil.example.com", status.Job.Error);
    }

    [Fact]
    public async Task AnExpiredLinkSaysToCopyAFreshOne()
    {
        _microsoft = _ => new HttpResponseMessage(HttpStatusCode.Forbidden);
        var mirror = Mirror();
        await mirror.RequestAsync(Link, IsoSha, 26300, "en-GB", "Shane", CancellationToken.None);

        await mirror.ProcessQueuedAsync(CancellationToken.None);

        Assert.Contains("copy a fresh one", (await mirror.GetStatusAsync(CancellationToken.None)).Job!.Error);
    }

    [Fact]
    public async Task AVolumeTooSmallForTheIsoFailsBeforeDownloading()
    {
        _free = 10;
        var mirror = Mirror();
        await mirror.RequestAsync(Link, IsoSha, 26300, "en-GB", "Shane", CancellationToken.None);

        await mirror.ProcessQueuedAsync(CancellationToken.None);

        Assert.Contains("data volume has", (await mirror.GetStatusAsync(CancellationToken.None)).Job!.Error);
    }

    [Fact]
    public async Task OneRequestAtATime_AndANewOneForALanguageReplacesItsIso()
    {
        var mirror = Mirror();
        await mirror.RequestAsync(Link, IsoSha, 26200, "en-GB", "Shane", CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => mirror.RequestAsync(Link, IsoSha, 26300, "en-GB", "Shane", CancellationToken.None));
        await mirror.ProcessQueuedAsync(CancellationToken.None);
        var old = Assert.Single((await mirror.GetStatusAsync(CancellationToken.None)).Media).FileName;

        await mirror.RequestAsync(Link, IsoSha, 26300, "en-GB", "Shane", CancellationToken.None);
        await mirror.ProcessQueuedAsync(CancellationToken.None);

        var medium = Assert.Single((await mirror.GetStatusAsync(CancellationToken.None)).Media);
        Assert.Equal(26300, medium.Build);
        Assert.False(File.Exists(Path.Combine(_root, "windows-media", old)));
        Assert.True(File.Exists(Path.Combine(_root, "windows-media", medium.FileName)));
    }

    /// <summary>A job.json saying "Downloading" with nothing downloading was left by a process that stopped part-way.</summary>
    [Fact]
    public async Task ADownloadLeftPartWayIsTakenUpAgain()
    {
        var folder = Path.Combine(_root, "windows-media");
        Directory.CreateDirectory(folder);
        var job = new WindowsRepairMediaJob(Link, IsoSha, 26300, "en-GB", "sig", "Shane", DateTimeOffset.UtcNow, "Downloading", null);
        await File.WriteAllTextAsync(Path.Combine(folder, "job.json"),
            System.Text.Json.JsonSerializer.Serialize(job, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));

        await Mirror().ProcessQueuedAsync(CancellationToken.None);

        Assert.Single((await Mirror().GetStatusAsync(CancellationToken.None)).Media);
    }

    private static HttpResponseMessage Redirect(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(location);
        return response;
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
