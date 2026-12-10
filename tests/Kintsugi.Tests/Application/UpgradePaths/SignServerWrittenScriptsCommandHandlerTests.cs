using Moq;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.ScriptApproval;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Application.UpgradePaths.Commands.SignServerWrittenScripts;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Application.UpgradePaths;

/// <summary>
/// Take and Sign without anyone pressing either (IP-970, 10 Dec 2026): a bucket whose signed script an earlier build of
/// this server wrote is moved to this build's script and signed, and a script a person edited is left for a person.
/// </summary>
public class SignServerWrittenScriptsCommandHandlerTests
{
    private const string OlderServerText = "# what an earlier build wrote\n";
    private const string EditedText = "# a person edited this and signed it\n";
    private const string SignedBy = "Kintsugi server 1.900+abc1234 (its own server-written script)";

    private static readonly string WingetBucket = PlatformBucket.ForPackageManager(PackageManagerCatalog.Winget);
    private static readonly string WingetNow = WingetUpgradeScript.Build();

    private readonly Mock<IUpgradePathRepository> _upgradePaths = new();
    private readonly Mock<IServerWrittenScriptRepository> _serverWritten = new();
    private readonly Mock<IArtifactSigningService> _signing = new();
    private readonly Mock<IScriptApprovalPublisher> _publisher = new();
    private readonly Mock<IUnitOfWork> _unitOfWork = new();
    private readonly Dictionary<string, List<UpgradePath>> _rowsByPlatform = new(StringComparer.Ordinal);
    private readonly List<UpgradePath> _unsignedWithCurrentText = new();
    private readonly List<string> _knownHashes = new() { ScriptContentHash.Of(OlderServerText) };
    private readonly List<ServerWrittenScript> _recorded = new();
    private readonly List<ScriptApprovalSubmission> _published = new();

    public SignServerWrittenScriptsCommandHandlerTests()
    {
        _upgradePaths
            .Setup(r => r.GetScriptUpgradePathsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string platform, CancellationToken _) =>
                _rowsByPlatform.TryGetValue(platform, out var rows) ? rows : new List<UpgradePath>());
        _upgradePaths
            .Setup(r => r.GetUnsignedRowsWithScriptAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string script, CancellationToken _) =>
                _unsignedWithCurrentText.Where(r => r.Script == script).ToList());
        _serverWritten.Setup(r => r.GetHashesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _knownHashes.ToList());
        _serverWritten
            .Setup(r => r.AddAsync(It.IsAny<ServerWrittenScript>(), It.IsAny<CancellationToken>()))
            .Callback((ServerWrittenScript s, CancellationToken _) => _recorded.Add(s))
            .Returns(Task.CompletedTask);
        _signing.Setup(s => s.Sign(It.IsAny<string>())).Returns<string?>(content => $"signed:{ScriptContentHash.Of(content!)}");
        _signing.Setup(s => s.GetPublicKeyFingerprint()).Returns("sha256:0123456789abcdef");
        _signing.Setup(s => s.GetPublicKeyPem()).Returns("-----BEGIN PUBLIC KEY-----\nAAAA\n-----END PUBLIC KEY-----\n");
        _publisher
            .Setup(p => p.PublishAsync(It.IsAny<ScriptApprovalSubmission>(), It.IsAny<CancellationToken>()))
            .Callback((ScriptApprovalSubmission s, CancellationToken _) => _published.Add(s))
            .ReturnsAsync(new ScriptApprovalPublishResult(ScriptApprovalPublishOutcome.PullRequestOpened, "https://example.invalid/pull/1"));
    }

    private SignServerWrittenScriptsCommandHandler CreateHandler() =>
        new(_upgradePaths.Object, _serverWritten.Object, _signing.Object, _publisher.Object, _unitOfWork.Object);

    private Task<SignServerWrittenScriptsResult> Run() =>
        CreateHandler().Handle(new SignServerWrittenScriptsCommand(SignedBy), CancellationToken.None);

    private UpgradePath Row(string applicationName, string platform, string script, string? signature)
    {
        var row = UpgradePath.Create(
            applicationName, platform, UpgradePathStatus.Found, "1.0", UpgradeMethod.Script,
            null, null, null, null, null, script, applicationName);
        if (signature is not null)
        {
            row.SignScript(signature);
        }

        if (!_rowsByPlatform.TryGetValue(platform, out var rows))
        {
            _rowsByPlatform[platform] = rows = new List<UpgradePath>();
        }

        rows.Add(row);
        return row;
    }

    [Fact]
    public async Task Handle_MovesABucketOnAnEarlierServerTextToThisBuildsScript_AndSignsAndPublishesIt()
    {
        var acrobat = Row("Adobe Acrobat (64-bit)", WingetBucket, OlderServerText, "signed:old");
        var displayLink = Row("DisplayLink Graphics", WingetBucket, OlderServerText, "signed:old");

        var result = await Run();

        Assert.Equal(new[] { WingetBucket }, result.Signed);
        foreach (var row in new[] { acrobat, displayLink })
        {
            Assert.Equal(WingetNow, row.Script);
            Assert.Equal($"signed:{ScriptContentHash.Of(WingetNow)}", row.ScriptSignature);
        }

        var published = Assert.Single(_published);
        Assert.Equal(ScriptContentHash.Of(WingetNow), published.Sha256);
        Assert.Equal(WingetBucket, published.PlatformBucket);
        Assert.Equal(SignedBy, published.SignedBy);
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Handle_LeavesAScriptAPersonEditedAndSigned_ForAPerson()
    {
        // Not a text any build wrote, so somebody chose it. Replacing it would undo their decision unseen.
        var edited = Row("Google Chrome", WingetBucket, EditedText, "signed:by-a-person");

        var result = await Run();

        Assert.Empty(result.Signed);
        Assert.Equal(EditedText, edited.Script);
        Assert.Equal("signed:by-a-person", edited.ScriptSignature);
        Assert.Contains(result.Notes, n => n.StartsWith(WingetBucket) && n.Contains("never wrote"));
        Assert.Empty(_published);
    }

    [Fact]
    public async Task Handle_InABucketHoldingBoth_TakesOnlyTheServersOwnText()
    {
        var ours = Row("DisplayLink Graphics", WingetBucket, OlderServerText, "signed:old");
        var edited = Row("Google Chrome", WingetBucket, EditedText, "signed:by-a-person");

        var result = await Run();

        Assert.Equal(new[] { WingetBucket }, result.Signed);
        Assert.Equal(WingetNow, ours.Script);
        Assert.Equal(EditedText, edited.Script);
        Assert.Equal("signed:by-a-person", edited.ScriptSignature);
    }

    [Fact]
    public async Task Handle_NeverSignsABucketNothingWasSignedIn()
    {
        // The first script per manager is still a person's to sign: an unsigned row, even on a text the server wrote,
        // is not a decision anyone made.
        var unsigned = Row("Notepad++", WingetBucket, OlderServerText, signature: null);

        var result = await Run();

        Assert.Empty(result.Signed);
        Assert.Equal(OlderServerText, unsigned.Script);
        Assert.Null(unsigned.ScriptSignature);
        Assert.Empty(_published);
    }

    [Fact]
    public async Task Handle_GivesTheSignatureToUnsignedRowsAlreadyHoldingThisBuildsScript()
    {
        Row("DisplayLink Graphics", WingetBucket, OlderServerText, "signed:old");
        var taken = UpgradePath.Create(
            "Zoom", WingetBucket, UpgradePathStatus.Found, "1.0", UpgradeMethod.Script,
            null, null, null, null, null, WingetNow, "Zoom.Zoom");
        _unsignedWithCurrentText.Add(taken);

        await Run();

        Assert.Equal($"signed:{ScriptContentHash.Of(WingetNow)}", taken.ScriptSignature);
    }

    [Fact]
    public async Task Handle_DoesNothingToABucketAlreadyOnThisBuildsScript()
    {
        var current = Row("DisplayLink Graphics", WingetBucket, WingetNow, "signed:current");

        var result = await Run();

        Assert.Empty(result.Signed);
        Assert.Equal("signed:current", current.ScriptSignature);
        Assert.Empty(_published);
    }

    [Fact]
    public async Task Handle_RecordsEachManagersScriptFromThisBuild_SoTheNextBuildKnowsItsOwn()
    {
        _knownHashes.Add(ScriptContentHash.Of(WingetNow));

        await Run();

        var expected = PackageManagerCatalog.All
            .Where(m => m.Name != PackageManagerCatalog.Winget)
            .Select(m => ScriptContentHash.Of(m.BuildScript()))
            .OrderBy(h => h);
        Assert.Equal(expected, _recorded.Select(r => r.Sha256).OrderBy(h => h));
        Assert.All(_recorded, r => Assert.StartsWith("pm:", r.Platform));
    }

    [Theory]
    [InlineData("")]
    [InlineData("861B21B65699A9252E8C799AAA9AB224ED4A99E68FA23232CFC82ADD1F62A3C9")]
    [InlineData("861b21b6")]
    public void Record_TakesOnlyALowercaseHexSha256(string sha256) =>
        Assert.Throws<Kintsugi.Domain.Exceptions.DomainException>(() => ServerWrittenScript.Record(sha256, WingetBucket));
}
