using Kintsugi.Application.AiSettings;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Application;

public class AiScriptOutputTests
{
    private static AiCatalogModelDto Model(string id, long? outputLimit) =>
        new(id, id, AiWireProtocol.Anthropic, true, false, 200000, null, OutputLimit: outputLimit);

    private static AiCatalogDto Catalog(params (string Provider, AiCatalogModelDto[] Models)[] providers) => new(null, false,
        providers.Select(p => new AiCatalogProviderDto(p.Provider, p.Provider, AiWireProtocol.Anthropic, null, true, false, null, p.Models)).ToList());

    [Fact]
    public void AModelTheCatalogueDoesNotKnow_GetsTheFallback()
    {
        var catalog = Catalog(("anthropic", [Model("claude-opus-5", 32000)]));

        Assert.Equal(AiScriptOutput.Fallback, AiScriptOutput.CeilingFor(catalog, "some-local-model"));
        Assert.Equal(AiScriptOutput.Fallback, AiScriptOutput.CeilingFor(Catalog(("anthropic", [Model("claude-opus-5", null)])), "claude-opus-5"));
    }

    [Fact]
    public void AVertexVersionSuffix_IsIgnored_AndTheSmallestListedLimitWins()
    {
        // A connection stores the id it calls; Vertex lists the same model with @version, and may cap it lower.
        var catalog = Catalog(
            ("anthropic", [Model("claude-sonnet-5", 64000)]),
            ("google-vertex", [Model("claude-sonnet-5@20261001", 24000)]));

        Assert.Equal(24000, AiScriptOutput.CeilingFor(catalog, "claude-sonnet-5"));
        Assert.Equal(24000, AiScriptOutput.CeilingFor(catalog, "claude-sonnet-5@default"));
    }

    [Fact]
    public void NoModelAsksForMoreThanTheCap()
    {
        Assert.Equal(AiScriptOutput.Max, AiScriptOutput.CeilingFor(Catalog(("google", [Model("gemini-3-pro", 65536)])), "gemini-3-pro"));
    }

    [Fact]
    public void ACatalogueCachedBeforeLimitsWereRead_SaysSo()
    {
        Assert.False(AiScriptOutput.HasOutputLimits(Catalog(("anthropic", [Model("claude-opus-5", null)]))));
        Assert.True(AiScriptOutput.HasOutputLimits(Catalog(("anthropic", [Model("claude-opus-5", 32000)]))));
    }
}
