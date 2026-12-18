using Moq;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.PatchFailures.Commands.PostRepairWaitingAlert;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Tests.Application.PatchFailures;

public class PostRepairWaitingAlertTests
{
    private const string Hook = "https://hooks.example.com/services/T/B/x";
    private readonly Mock<IDeviceInvestigationRepository> _settings = new();
    private readonly Mock<IChatWebhookClient> _chat = new();
    private readonly List<string> _posted = [];

    public PostRepairWaitingAlertTests()
    {
        _settings.Setup(s => s.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(DeviceInvestigationSettings.Create(false, Hook, "https://kintsugi.example.com"));
        _chat.Setup(c => c.PostAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, text, _) => _posted.Add(text)).Returns(Task.CompletedTask);
    }

    private PostRepairWaitingAlertCommandHandler Handler() => new(_settings.Object, _chat.Object);

    [Fact]
    public async Task ARepairWaiting_SaysWhichCvesSigningItFixes_AndLinksToRepairDrafts()
    {
        var posted = await Handler().Handle(
            new PostRepairWaitingAlertCommand([new RepairWaiting("7-Zip", "Windows", ["CVE-2026-0002", "CVE-2026-0001"])]), CancellationToken.None);

        Assert.True(posted);
        var text = Assert.Single(_posted);
        Assert.Contains("waiting for your signature. Nothing runs until you sign it", text);
        Assert.Contains("7-Zip (Windows): signing it lets Kintsugi fix CVE-2026-0001, CVE-2026-0002", text);
        Assert.EndsWith("https://kintsugi.example.com/#/applications/repair-drafts", text);
    }

    [Fact]
    public async Task OutsidersText_CannotMentionAChannelOrCarryALink()
    {
        await Handler().Handle(
            new PostRepairWaitingAlertCommand([new RepairWaiting("<!channel> http://evil.example", "Windows", ["CVE-2026-0001"])]), CancellationToken.None);

        var text = Assert.Single(_posted);
        Assert.DoesNotContain("<", text);
        Assert.DoesNotContain("http://evil", text);
    }

    [Fact]
    public async Task MoreThanTenRepairs_AreCounted_AndMoreThanThreeCvesAreCounted()
    {
        var many = Enumerable.Range(1, 12).Select(i => new RepairWaiting("App" + i, "Windows", ["CVE-2026-1001", "CVE-2026-1002", "CVE-2026-1003", "CVE-2026-1004"])).ToList();

        await Handler().Handle(new PostRepairWaitingAlertCommand(many), CancellationToken.None);

        var text = Assert.Single(_posted);
        Assert.Contains("…and 2 more.", text);
        Assert.Contains("and 1 more", text);
        Assert.DoesNotContain("App11", text);
    }

    [Fact]
    public async Task WithoutAWebhook_NothingIsPosted_AndARefusingWebhookIsNotAnError()
    {
        _settings.Setup(s => s.GetSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(DeviceInvestigationSettings.Create(false, null, null));
        Assert.False(await Handler().Handle(new PostRepairWaitingAlertCommand([new RepairWaiting("A", "Windows", ["CVE-2026-0001"])]), CancellationToken.None));
        _chat.Verify(c => c.PostAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        _settings.Setup(s => s.GetSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(DeviceInvestigationSettings.Create(false, Hook, null));
        _chat.Setup(c => c.PostAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException(Hook));
        Assert.False(await Handler().Handle(new PostRepairWaitingAlertCommand([new RepairWaiting("A", "Windows", ["CVE-2026-0001"])]), CancellationToken.None));
    }
}
