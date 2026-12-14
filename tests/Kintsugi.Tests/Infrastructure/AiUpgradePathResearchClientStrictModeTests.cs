using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Kintsugi.Application.AiSettings;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Domain.Enums;
using Kintsugi.Infrastructure.Ai;

namespace Kintsugi.Tests.Infrastructure;

/// <summary>
/// How <see cref="AiUpgradePathResearchClient.GenerateScriptAsync"/> treats a <see cref="StrictModePropertyCheck"/>
/// finding (IP-1169). It is advisory, like the download check: the repair pass is told, and a draft that passed every
/// analyzer is never lost because the repair went wrong. The check is text matching and flags objects that are never
/// <c>$null</c> too, so throwing such a draft away would cost a good script over a false positive. Kept in its own
/// file, apart from <see cref="AiUpgradePathResearchClientTests"/>, which another open pull request edits.
/// </summary>
public class AiUpgradePathResearchClientStrictModeTests
{
    private static readonly AiProviderSettings AnthropicSettings = new(AiProvider.Anthropic, "sk-test-key", null, "claude-sonnet-5");

    private static readonly UpgradePathScriptGenerationRequest WindowsRequest = new("Example App", "Windows", new[] { "1.0" });

    // Passes every analyzer, downloads nothing, and reads $Props.PSObject.Properties with no $null check: the shape of the
    // Visual C++ v14 (x86) helper that threw "The property 'Properties' cannot be found" on every PC.
    private const string FlaggedScript = """
        Set-StrictMode -Version Latest
        $ErrorActionPreference = 'Stop'
        # Usage: --appName <name> --appId <id> (--update-version | --update)
        function Get-RegValue {
            param($Props, [string]$Name)
            $p = $Props.PSObject.Properties[$Name]
            if ($null -ne $p) { return [string]$p.Value }
            return ''
        }
        [Console]::Out.WriteLine((Get-RegValue -Props $args -Name 'Count'))
        """;

    private static readonly string FixedScript =
        FlaggedScript.Replace("    $p = $Props.PSObject", "    if ($null -eq $Props) { return '' }\n    $p = $Props.PSObject");

    private class QueueingHandler : HttpMessageHandler
    {
        private readonly Queue<string> _answers;
        public List<string> Bodies { get; } = new();

        public QueueingHandler(params string[] answers) => _answers = new Queue<string>(answers);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            if (_answers.Count == 0)
            {
                throw new InvalidOperationException($"No more canned responses queued, but got another request: {request.Method} {request.RequestUri}");
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { content = new[] { new { type = "text", text = _answers.Dequeue() } } }),
            };
        }
    }

    private static AiUpgradePathResearchClient CreateClient(HttpMessageHandler handler) => new(
        new HttpClient(handler, disposeHandler: false),
        TestAiEngine.Over(handler),
        FakeGitHubSettings.Provider(),
        Mock.Of<IGooseCliClient>(),
        Mock.Of<IClaudeAgentSdkClient>(),
        Mock.Of<IAiBudgetService>(),
        Catalog(),
        Mock.Of<IArtifactSigningService>(),
        NullLogger<AiUpgradePathResearchClient>.Instance);

    private static IAiModelCatalog Catalog()
    {
        var empty = new AiCatalogDto(null, false, []);
        return Mock.Of<IAiModelCatalog>(c => c.GetAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>()) == Task.FromResult(empty));
    }

    [Fact]
    public void TheFixturesAreWhatTheTestsSayTheyAre()
    {
        Assert.NotEmpty(StrictModePropertyCheck.FindProblems(FlaggedScript));
        Assert.Empty(StrictModePropertyCheck.FindProblems(FixedScript));
    }

    [Fact]
    public async Task AFlaggedDraft_IsSentForRepairWithTheFinding_AndTheRepairIsKept()
    {
        var handler = new QueueingHandler(FlaggedScript, FixedScript);

        var result = await CreateClient(handler).GenerateScriptAsync(AnthropicSettings, WindowsRequest, CancellationToken.None);

        Assert.Equal(UpgradePathStatus.Found, result.Status);
        Assert.Equal(FixedScript.Trim(), result.Script);
        Assert.Null(result.Notes);
        Assert.Equal(2, handler.Bodies.Count);
        Assert.Contains("Set-StrictMode check", handler.Bodies[1]);
    }

    [Fact]
    public async Task WhenTheRepairAnswersInProse_TheOriginalIsKeptWithTheFindingInItsNotes()
    {
        var handler = new QueueingHandler(FlaggedScript, "I don't think this needs changing: the helper is only ever called with an object.");

        var result = await CreateClient(handler).GenerateScriptAsync(AnthropicSettings, WindowsRequest, CancellationToken.None);

        Assert.Equal(UpgradePathStatus.Found, result.Status);
        Assert.Equal(FlaggedScript.Trim(), result.Script);
        Assert.Contains("Set-StrictMode check", result.Notes);
        Assert.Contains("$Props.PSObject.Properties", result.Notes);
    }

    [Fact]
    public async Task WhenTheRepairFailsValidation_TheOriginalIsKeptWithTheFindingInItsNotes()
    {
        // No --update-version or --update: the CLI contract check refuses it.
        const string brokenRepair = "Set-StrictMode -Version Latest\n# --appName --appId\n[Console]::Out.WriteLine('1.0')\n";
        var handler = new QueueingHandler(FlaggedScript, brokenRepair);

        var result = await CreateClient(handler).GenerateScriptAsync(AnthropicSettings, WindowsRequest, CancellationToken.None);

        Assert.Equal(UpgradePathStatus.Found, result.Status);
        Assert.Equal(FlaggedScript.Trim(), result.Script);
        Assert.Contains("Set-StrictMode check", result.Notes);
    }

    [Fact]
    public async Task WhenTheRepairIsStillFlagged_TheRepairIsKeptWithTheFindingInItsNotes()
    {
        var stillFlagged = FlaggedScript.Replace("'Count'", "'Length'");
        var handler = new QueueingHandler(FlaggedScript, stillFlagged);

        var result = await CreateClient(handler).GenerateScriptAsync(AnthropicSettings, WindowsRequest, CancellationToken.None);

        Assert.Equal(UpgradePathStatus.Found, result.Status);
        Assert.Equal(stillFlagged.Trim(), result.Script);
        Assert.Contains("Set-StrictMode check", result.Notes);
    }
}
