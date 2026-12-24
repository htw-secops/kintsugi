using Kintsugi.Infrastructure.Vulnerabilities;

namespace Kintsugi.Tests.Infrastructure;

/// <summary>IP-1341: Ubuntu's own verdict, parsed from a saved real response (trimmed to four packages).</summary>
public class UbuntuCveClientTests
{
    private static byte[] Fixture()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Kintsugi.sln")))
            directory = directory.Parent;
        return File.ReadAllBytes(Path.Combine(
            directory!.FullName, "tests", "Kintsugi.Tests", "Infrastructure", "Fixtures", "ubuntu-cve-2024-9680.json"));
    }

    [Fact]
    public void Parse_ReadsStatusPerPackageAndRelease()
    {
        var rows = UbuntuCveClient.Parse(Fixture());

        // mozjs91 is the case that started this: ignored on 22.04, and gone (DNE) from 24.04.
        Assert.Equal("ignored", rows.Single(r => r.SourcePackage == "mozjs91" && r.Release == "jammy").Status);
        Assert.Equal("DNE", rows.Single(r => r.SourcePackage == "mozjs91" && r.Release == "noble").Status);
        Assert.Equal("not-affected", rows.Single(r => r.SourcePackage == "firefox" && r.Release == "noble").Status);
    }

    [Fact]
    public void Parse_TakesTheFixedVersionOnlyFromAReleasedStatus()
    {
        var rows = UbuntuCveClient.Parse(Fixture());

        Assert.Equal("131.0.2+build1-0ubuntu0.20.04.1", rows.Single(r => r.SourcePackage == "firefox" && r.Release == "focal").FixedVersion);
        Assert.All(rows.Where(r => r.Status != "released"), r => Assert.Null(r.FixedVersion));
    }

    [Fact]
    public void Parse_LeavesOutUpstream_BecauseNoHostRunsIt()
    {
        Assert.DoesNotContain(UbuntuCveClient.Parse(Fixture()), r => r.Release == "upstream");
    }

    [Fact]
    public void Parse_KeepsOneRowPerPackageAndRelease_PreferringARelease()
    {
        var json = """
            {"packages":[{"name":"p","statuses":[
              {"release_codename":"jammy","status":"needed","description":""},
              {"release_codename":"jammy","status":"released","description":"1.2-3"}]}]}
            """u8.ToArray();

        var row = Assert.Single(UbuntuCveClient.Parse(json));
        Assert.Equal("released", row.Status);
        Assert.Equal("1.2-3", row.FixedVersion);
    }

    [Fact]
    public void Parse_RefusesAnAnswerWithNoPackageList() =>
        Assert.Throws<InvalidOperationException>(() => UbuntuCveClient.Parse("""{"id":"CVE-1"}"""u8.ToArray()));

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("CVE-2024-9680/../x")]
    [InlineData("not-a-cve")]
    public async Task GetAsync_SendsOnlyAWellFormedCveId(string id)
    {
        var client = new UbuntuCveClient(new HttpClient(new Refuses()));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetAsync(id, default));
    }

    private sealed class Refuses : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No request should be made.");
    }
}
