using Moq;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.DeviceInvestigations;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Tests.Application;

/// <summary>The optional second webhook, for the CVE alert: saved, kept when left blank, removed on request, and what the test
/// message goes to.</summary>
public class DeviceInvestigationCveWebhookTests
{
    private const string Main = "https://hooks.example.com/main";
    private const string Cve = "https://hooks.example.com/cve";

    private readonly Mock<IDeviceInvestigationRepository> _repository = new();
    private readonly Mock<IChatWebhookClient> _chat = new();
    private readonly Mock<IUnitOfWork> _unitOfWork = new();
    private DeviceInvestigationSettings? _stored;

    private DeviceInvestigationSettingsHandlers Handlers()
    {
        _repository.Setup(r => r.GetSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _stored);
        _repository.Setup(r => r.AddSettingsAsync(It.IsAny<DeviceInvestigationSettings>(), It.IsAny<CancellationToken>()))
            .Callback<DeviceInvestigationSettings, CancellationToken>((s, _) => _stored = s).Returns(Task.CompletedTask);
        return new DeviceInvestigationSettingsHandlers(_repository.Object, _chat.Object, _unitOfWork.Object);
    }

    private static UpdateDeviceInvestigationSettingsCommand Save(string? cve = null, bool clearCve = false) =>
        new(false, Main, null, false, CveAlertWebhookUrl: cve, ClearCveAlertWebhook: clearCve);

    [Fact]
    public async Task TheCveWebhook_IsSaved_KeptWhenBlank_AndRemovedOnRequest()
    {
        var handlers = Handlers();

        var saved = await handlers.Handle(Save(Cve), CancellationToken.None);
        Assert.True(saved.HasCveAlertWebhook);

        var kept = await handlers.Handle(Save(null), CancellationToken.None);
        Assert.True(kept.HasCveAlertWebhook);
        Assert.Equal(Cve, _stored!.CveAlertWebhookUrl);

        var removed = await handlers.Handle(Save(null, clearCve: true), CancellationToken.None);
        Assert.False(removed.HasCveAlertWebhook);
        Assert.Null(_stored.CveAlertWebhookUrl);
        Assert.Equal(Main, _stored.SlackWebhookUrl);
    }

    [Fact]
    public async Task ACveWebhook_ThatIsNotHttps_IsRefused()
    {
        var handlers = Handlers();

        await Assert.ThrowsAnyAsync<Exception>(() => handlers.Handle(Save("http://hooks.example.com/cve"), CancellationToken.None));
    }

    [Fact]
    public async Task TheCveTest_GoesToTheCveWebhook_AndFallsBackToTheMainOne()
    {
        var handlers = Handlers();
        await handlers.Handle(Save(), CancellationToken.None);

        await handlers.Handle(new SendTestDeviceInvestigationAlertCommand(CveAlert: true), CancellationToken.None);
        _chat.Verify(c => c.PostAsync(Main, It.Is<string>(t => t.Contains("exploited CVEs")), It.IsAny<CancellationToken>()), Times.Once);

        await handlers.Handle(Save(Cve), CancellationToken.None);
        await handlers.Handle(new SendTestDeviceInvestigationAlertCommand(CveAlert: true), CancellationToken.None);
        _chat.Verify(c => c.PostAsync(Cve, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);

        // The device report's own test is unaffected.
        await handlers.Handle(new SendTestDeviceInvestigationAlertCommand(), CancellationToken.None);
        _chat.Verify(c => c.PostAsync(Main, It.Is<string>(t => t.Contains("unstable devices")), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TheCveTest_WithNoWebhookAtAll_SaysSo()
    {
        await Assert.ThrowsAsync<ConflictException>(
            () => Handlers().Handle(new SendTestDeviceInvestigationAlertCommand(CveAlert: true), CancellationToken.None));
    }
}
