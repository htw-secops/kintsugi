using Moq;
using Kintsugi.Application.AssetRegister;
using Kintsugi.Application.AssetRegister.Commands.UpdateAssetRegisterSettings;
using Kintsugi.Application.AssetRegister.Queries.GetAssetRegisterSettings;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;
using MediatR;

namespace Kintsugi.Tests.Application.AssetRegister;

/// <summary>IP-1257: the host-removal caller list saves and reads back through the settings command, and is capped.</summary>
public class UpdateAssetRegisterSettingsTests
{
    private readonly Mock<IAssetRegisterSettingsRepository> _repository = new();
    private readonly Mock<IAssetRecordRepository> _records = new();
    private readonly Mock<IUnitOfWork> _unitOfWork = new();
    private AssetRegisterSettings? _stored;

    private UpdateAssetRegisterSettingsCommandHandler Handler()
    {
        _repository.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _stored);
        _repository.Setup(r => r.AddAsync(It.IsAny<AssetRegisterSettings>(), It.IsAny<CancellationToken>()))
            .Callback((AssetRegisterSettings s, CancellationToken _) => _stored = s).Returns(Task.CompletedTask);
        var sender = new Mock<ISender>();
        sender.Setup(s => s.Send(It.IsAny<GetAssetRegisterSettingsQuery>(), It.IsAny<CancellationToken>()))
            .Returns((GetAssetRegisterSettingsQuery q, CancellationToken t) =>
                new GetAssetRegisterSettingsQueryHandler(_repository.Object, _records.Object).Handle(q, t));
        return new(_repository.Object, sender.Object, _unitOfWork.Object);
    }

    [Fact]
    public async Task RemovalCallers_RoundTrip_AndAnOlderPageThatSendsNoneKeepsThem()
    {
        var saved = await Handler().Handle(
            new UpdateAssetRegisterSettingsCommand(false, null, "https://x.example.com/", ["health@example.com"], RemovalCallers: [" Remove@Example.com "]),
            CancellationToken.None);
        Assert.Equal(["remove@example.com"], saved.RemovalCallers);
        Assert.Equal(["health@example.com"], saved.HealthCallers);
        Assert.Empty(saved.KevCallers);

        // A settings page that predates the list sends null, which keeps it; an empty list clears it on purpose.
        var kept = await Handler().Handle(
            new UpdateAssetRegisterSettingsCommand(false, null, "https://x.example.com/", ["health@example.com"]), CancellationToken.None);
        Assert.Equal(["remove@example.com"], kept.RemovalCallers);
        var cleared = await Handler().Handle(
            new UpdateAssetRegisterSettingsCommand(false, null, "https://x.example.com/", ["health@example.com"], RemovalCallers: []), CancellationToken.None);
        Assert.Empty(cleared.RemovalCallers);
    }

    [Fact]
    public void TheValidator_CapsRemovalCallersAtTwenty_AndWantsEmailAddresses()
    {
        var validator = new UpdateAssetRegisterSettingsCommandValidator();
        List<string> Callers(int n) => Enumerable.Range(0, n).Select(i => $"u{i}@example.com").ToList();

        Assert.True(validator.Validate(new UpdateAssetRegisterSettingsCommand(false, null, null, [], RemovalCallers: Callers(20))).IsValid);
        Assert.False(validator.Validate(new UpdateAssetRegisterSettingsCommand(false, null, null, [], RemovalCallers: Callers(21))).IsValid);
        Assert.False(validator.Validate(new UpdateAssetRegisterSettingsCommand(false, null, null, [], RemovalCallers: ["nope"])).IsValid);
    }
}
