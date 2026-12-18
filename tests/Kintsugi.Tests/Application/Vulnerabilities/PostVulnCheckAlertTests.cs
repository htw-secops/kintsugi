using Moq;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Vulnerabilities.Commands.PostVulnCheckAlert;
using Kintsugi.Application.Vulnerabilities.Queries.GetCveImpact;
using Kintsugi.Domain.Entities;
using MediatR;

namespace Kintsugi.Tests.Application.Vulnerabilities;

/// <summary>The chat alert for a CVE VulnCheck has just listed: only a doubtful or confirmed one, in the screen's own words,
/// and never raw outsider text.</summary>
public class PostVulnCheckAlertTests
{
    private const string Hook = "https://hooks.example.com/abc";

    private readonly Mock<IDeviceInvestigationRepository> _settings = new();
    private readonly Mock<ISender> _sender = new();
    private readonly Mock<IChatWebhookClient> _chat = new();
    private readonly List<string> _posted = new();

    public PostVulnCheckAlertTests()
    {
        _settings.Setup(s => s.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(DeviceInvestigationSettings.Create(false, Hook, "https://kintsugi.example.com"));
        _chat.Setup(c => c.PostAsync(Hook, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, text, _) => _posted.Add(text)).Returns(Task.CompletedTask);
    }

    private PostVulnCheckAlertCommandHandler Handler() => new(_settings.Object, _sender.Object, _chat.Object);

    private void Impact(string cve, bool impacted, string basis, string? vendor = "Rejetto", string? product = "hfs2", params string[] updateStates) =>
        _sender.Setup(s => s.Send(It.Is<GetCveImpactQuery>(q => q.CveId == cve), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CveImpactDto(
                cve, impacted, basis, "headline", Array.Empty<string>(), Array.Empty<ImpactEvidenceDto>(),
                updateStates.Select(u => new ImpactFixDto("App", "1.0", 2, "application", u)).ToList(), null,
                new CveImpactFactsDto(null, null, false, null, null, vendor, product, null, null)));

    [Fact]
    public async Task ACveWithNothingToInstall_SaysToMitigate_OnlyWhenEveryFixIsKnownCurrent()
    {
        Impact("CVE-2026-1001", true, CveImpactBasis.Confirmed, "Acme", "Widget", ImpactUpdateState.None);
        Impact("CVE-2026-1002", true, CveImpactBasis.Confirmed, "Acme", "Gadget", ImpactUpdateState.None, ImpactUpdateState.Available);
        Impact("CVE-2026-1003", true, CveImpactBasis.Assumed, "Acme", "Gizmo", ImpactUpdateState.None);

        await Handler().Handle(new PostVulnCheckAlertCommand(new[] { "CVE-2026-1001", "CVE-2026-1002", "CVE-2026-1003" }), CancellationToken.None);

        var text = Assert.Single(_posted);
        Assert.Contains("CVE-2026-1001 (Acme Widget): found on your devices. No newer version is known, so mitigate it", text);
        Assert.Contains("CVE-2026-1002 (Acme Gadget): found on your devices" + Environment.NewLine, text);
        Assert.Contains("CVE-2026-1003 (Acme Gizmo): may affect you, not confirmed" + Environment.NewLine, text);
    }

    [Fact]
    public async Task WithoutAWebhook_NothingIsAsked_AndNothingIsPosted()
    {
        _settings.Setup(s => s.GetSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(DeviceInvestigationSettings.Create(false, null, null));

        var outcome = await Handler().Handle(new PostVulnCheckAlertCommand(new[] { "CVE-2026-1001" }), CancellationToken.None);

        Assert.False(outcome.Posted);
        _sender.Verify(s => s.Send(It.IsAny<GetCveImpactQuery>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AConfirmedAndADoubtfulCve_AreOneMessage_ConfirmedFirst()
    {
        Impact("CVE-2026-1001", true, CveImpactBasis.Assumed);
        Impact("CVE-2026-1002", true, CveImpactBasis.Confirmed, "Google", "Chrome");

        var outcome = await Handler().Handle(new PostVulnCheckAlertCommand(new[] { "CVE-2026-1001", "CVE-2026-1002" }), CancellationToken.None);

        Assert.True(outcome.Posted);
        var text = Assert.Single(_posted);
        Assert.True(text.IndexOf("CVE-2026-1002", StringComparison.Ordinal) < text.IndexOf("CVE-2026-1001", StringComparison.Ordinal));
        Assert.Contains("CVE-2026-1002 (Google Chrome): found on your devices", text);
        Assert.Contains("CVE-2026-1001 (Rejetto hfs2): may affect you, not confirmed", text);
        Assert.Contains("https://kintsugi.example.com/#/vulnerabilities", text);
    }

    [Fact]
    public async Task ACveAlertWebhook_WhenSaved_TakesThePostInsteadOfTheMainOne()
    {
        const string CveHook = "https://hooks.example.com/cve-channel";
        _settings.Setup(s => s.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(DeviceInvestigationSettings.Create(false, Hook, "https://kintsugi.example.com", cveAlertWebhookUrl: CveHook));
        _chat.Setup(c => c.PostAsync(CveHook, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, text, _) => _posted.Add(text)).Returns(Task.CompletedTask);
        Impact("CVE-2026-1001", true, CveImpactBasis.Assumed);

        var outcome = await Handler().Handle(new PostVulnCheckAlertCommand(new[] { "CVE-2026-1001" }), CancellationToken.None);

        Assert.True(outcome.Posted);
        _chat.Verify(c => c.PostAsync(CveHook, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _chat.Verify(c => c.PostAsync(Hook, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ACveThatIsCheckedAndNotImpacted_IsLeftOut_AndAloneItPostsNothing()
    {
        Impact("CVE-2026-1001", false, CveImpactBasis.Checked);

        var outcome = await Handler().Handle(new PostVulnCheckAlertCommand(new[] { "CVE-2026-1001" }), CancellationToken.None);

        Assert.False(outcome.Posted);
        Assert.Empty(_posted);
    }

    [Fact]
    public async Task OutsiderText_CannotReachTheChannelAsAMentionOrALink()
    {
        Impact("CVE-2026-1001", true, CveImpactBasis.Assumed, "<!channel> https://evil.example", "<@U123>|click");

        await Handler().Handle(new PostVulnCheckAlertCommand(new[] { "CVE-2026-1001" }), CancellationToken.None);

        var text = Assert.Single(_posted);
        Assert.DoesNotContain("<", text);
        Assert.DoesNotContain("@", text);
        Assert.DoesNotContain("|", text);
    }

    [Fact]
    public async Task AnIdThatIsNotACve_IsNeverAskedAbout()
    {
        await Handler().Handle(new PostVulnCheckAlertCommand(new[] { "../etc/passwd", "CVE-2026" }), CancellationToken.None);

        _sender.Verify(s => s.Send(It.IsAny<GetCveImpactQuery>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task MoreThanTenCves_NameTenAndCountTheRest()
    {
        var ids = Enumerable.Range(1, 12).Select(i => $"CVE-2026-{1000 + i}").ToArray();
        foreach (var id in ids)
        {
            Impact(id, true, CveImpactBasis.Assumed);
        }

        await Handler().Handle(new PostVulnCheckAlertCommand(ids), CancellationToken.None);

        var text = Assert.Single(_posted);
        Assert.Equal(PostVulnCheckAlertCommandHandler.MaxListed, text.Split('\n').Count(l => l.StartsWith("• ")));
        Assert.Contains("…and 2 more.", text);
    }

    [Fact]
    public async Task AWebhookThatRefuses_IsReportedByTypeOnly()
    {
        Impact("CVE-2026-1001", true, CveImpactBasis.Assumed);
        _chat.Setup(c => c.PostAsync(Hook, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("answered 404 for " + Hook));

        var outcome = await Handler().Handle(new PostVulnCheckAlertCommand(new[] { "CVE-2026-1001" }), CancellationToken.None);

        Assert.False(outcome.Posted);
        Assert.Equal(nameof(HttpRequestException), outcome.RefusedBy);
    }
}
