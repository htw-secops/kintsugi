using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Kintsugi.Tests.Application.Baselines;
using Kintsugi.WebApi.Controllers;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.Tests.WebApi;

/// <summary>The signed apt repair list (IP-1340): the seed file is well formed, a fingerprint can only be a 40-character
/// hex string, the response verifies the way the agent verifies it, and both halves of the agent-route checklist hold.</summary>
public class AptRepairListTests : IClassFixture<ControllerRouteGateTests.RouteTableFactory>
{
    private readonly ControllerRouteGateTests.RouteTableFactory _factory;

    public AptRepairListTests(ControllerRouteGateTests.RouteTableFactory factory) => _factory = factory;

    private static string Seed() => File.ReadAllText(Path.Combine(RepoRoot(), "src", "Kintsugi.WebApi", "AptRepair", "apt-repair-list.json"));

    [Fact]
    public void TheSeedNamesHttpsSourcesAndPinsEveryKeyToFortyHexCharacters()
    {
        using var document = JsonDocument.Parse(Seed());
        // The kind and a version that only goes up: the agent refuses a text of another kind and an older version (IP-1340 review).
        Assert.Equal("apt-repair-list", document.RootElement.GetProperty("kind").GetString());
        Assert.True(document.RootElement.GetProperty("version").GetInt32() >= 1);
        var sources = document.RootElement.GetProperty("sources").EnumerateArray().ToList();
        var keys = document.RootElement.GetProperty("keys").EnumerateArray().ToList();
        Assert.NotEmpty(sources);
        Assert.NotEmpty(keys);

        foreach (var source in sources)
        {
            var replaceWith = source.GetProperty("replaceWith").GetString()!;
            Assert.StartsWith("https://", replaceWith);
            Assert.DoesNotContain(replaceWith, char.IsWhiteSpace);
            Assert.False(string.IsNullOrWhiteSpace(source.GetProperty("match").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(source.GetProperty("inFilesMatching").GetString()));
        }

        foreach (var key in keys)
        {
            var host = key.GetProperty("host").GetString()!;
            var url = new Uri(key.GetProperty("url").GetString()!);
            Assert.Equal("https", url.Scheme);
            Assert.Equal(host, url.Host);
            var fingerprints = key.GetProperty("fingerprints").EnumerateArray().Select(f => f.GetString()!).ToList();
            Assert.NotEmpty(fingerprints);
            Assert.All(fingerprints, f => Assert.Matches("^[0-9A-F]{40}$", f));
        }
    }

    [Fact]
    public async Task TheResponseCarriesTheFileAsSignedAndTheAgentWouldAcceptIt()
    {
        var signer = BaselineTestData.SigningService();
        var result = await new AptRepairListController(signer).Get("SERIAL", CancellationToken.None);

        var dto = Assert.IsType<AptRepairListDto>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(Seed(), dto.Content);
        Assert.True(BaselineTestData.AgentWouldAccept(signer.GetPublicKeyPem(), dto.Content, dto.Signature));
        Assert.False(BaselineTestData.AgentWouldAccept(signer.GetPublicKeyPem(), dto.Content + " ", dto.Signature));
    }

    [Fact]
    public void TheAgentRouteCarriesRequireAgentIdentity()
    {
        var endpoint = _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText?.TrimStart('/') == "api/apt-repair-list"
                && e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("GET") == true);

        Assert.NotNull(endpoint.Metadata.GetMetadata<RequireAgentIdentityAttribute>());
    }

    [Theory]
    [InlineData("/api/apt-repair-list")]
    [InlineData("/api/Apt-Repair-List/")]
    public void NginxRequiresAFleetCertificateOnTheRoute(string path)
    {
        var agentLocation = Regex.Match(File.ReadAllText(Path.Combine(RepoRoot(), "nginx", "default.conf")), @"location ~\* (\^/api/\(host\|[^ ]+) \{");
        Assert.True(agentLocation.Success, "the agent-certificate location was not found in nginx/default.conf");
        Assert.Matches(new Regex(agentLocation.Groups[1].Value, RegexOptions.IgnoreCase), path);
    }

    [Fact]
    public void TheRootClaudeMdQuotesTheSameRegex() =>
        Assert.Contains("wifi-results|apt-repair-list", File.ReadAllText(Path.Combine(RepoRoot(), "CLAUDE.md")));

    [Fact]
    public void TheSeedIsCopiedNextToTheBinaries() =>
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "AptRepair", "apt-repair-list.json")));

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Kintsugi.sln")))
        {
            directory = directory.Parent;
        }

        return directory!.FullName;
    }
}
