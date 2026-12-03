using Moq;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.PatchingPolicy.Commands.UpdatePatchingPolicySettings;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;
using Kintsugi.Tests.Domain;

namespace Kintsugi.Tests.Application.PatchingPolicy;

public class UpdatePatchingPolicySettingsCommandHandlerTests
{
    private readonly Mock<IPatchingPolicySettingsRepository> _repository = new();
    private readonly Mock<IUnitOfWork> _unitOfWork = new();

    private UpdatePatchingPolicySettingsCommandHandler CreateHandler() => new(_repository.Object, _unitOfWork.Object);

    [Fact]
    public async Task Handle_WhenNoSettingsExistYet_CreatesThem()
    {
        _repository.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync((PatchingPolicySettings?)null);

        var result = await CreateHandler().Handle(
            new UpdatePatchingPolicySettingsCommand(7, PatchingTimeUnit.Days, 1, PatchingTimeUnit.Days, 3), CancellationToken.None);

        Assert.Equal(7, result.IntervalValue);
        _repository.Verify(r => r.AddAsync(It.IsAny<PatchingPolicySettings>(), It.IsAny<CancellationToken>()), Times.Once);
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Handle_WhenSettingsAlreadyExist_UpdatesThemInPlace()
    {
        var existing = PatchingPolicySettings.Create(7, PatchingTimeUnit.Days, 1, PatchingTimeUnit.Days, 3);
        _repository.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(existing);

        var result = await CreateHandler().Handle(
            new UpdatePatchingPolicySettingsCommand(14, PatchingTimeUnit.Days, 2, PatchingTimeUnit.Days, 5), CancellationToken.None);

        Assert.Equal(14, result.IntervalValue);
        Assert.Equal(14, existing.IntervalValue);
        _repository.Verify(r => r.AddAsync(It.IsAny<PatchingPolicySettings>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_RoundTripsTheBranding_IntoTheEntityAndTheReturnedDto()
    {
        PatchingPolicySettings? added = null;
        _repository.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync((PatchingPolicySettings?)null);
        _repository.Setup(r => r.AddAsync(It.IsAny<PatchingPolicySettings>(), It.IsAny<CancellationToken>()))
            .Callback<PatchingPolicySettings, CancellationToken>((s, _) => added = s);
        var logo = PatchingPolicySettingsTests.Png();

        var result = await CreateHandler().Handle(
            new UpdatePatchingPolicySettingsCommand(7, PatchingTimeUnit.Days, 1, PatchingTimeUnit.Days, 3, " Example Corp IT ", logo),
            CancellationToken.None);

        Assert.Equal("Example Corp IT", result.OrganisationName);
        Assert.Equal(logo, result.OrganisationLogoPng);
        Assert.Equal("Example Corp IT", added!.OrganisationName);
        Assert.Equal(logo, added.OrganisationLogoPng);
    }

    [Fact]
    public async Task Handle_WithNoBranding_ClearsWhatWasSaved()
    {
        var existing = PatchingPolicySettings.Create(7, PatchingTimeUnit.Days, 1, PatchingTimeUnit.Days, 3);
        existing.UpdateBranding("Example Corp IT", PatchingPolicySettingsTests.Png());
        _repository.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(existing);

        var result = await CreateHandler().Handle(
            new UpdatePatchingPolicySettingsCommand(7, PatchingTimeUnit.Days, 1, PatchingTimeUnit.Days, 3, null, null), CancellationToken.None);

        Assert.Null(result.OrganisationName);
        Assert.Null(result.OrganisationLogoPng);
        Assert.Null(existing.OrganisationName);
    }

    [Fact]
    public async Task Handle_WithANonPngLogo_ThrowsAndSavesNothing()
    {
        _repository.Setup(r => r.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(PatchingPolicySettings.Create(7, PatchingTimeUnit.Days, 1, PatchingTimeUnit.Days, 3));

        await Assert.ThrowsAsync<DomainException>(() => CreateHandler().Handle(
            new UpdatePatchingPolicySettingsCommand(7, PatchingTimeUnit.Days, 1, PatchingTimeUnit.Days, 3, null, "GIF89a"u8.ToArray()),
            CancellationToken.None));
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_SavesTheWindowsTargetReleaseUpperCase_AndAMissingOneTurnsFeatureUpgradesOff()
    {
        var existing = PatchingPolicySettings.Create(7, PatchingTimeUnit.Days, 1, PatchingTimeUnit.Days, 3);
        _repository.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(existing);

        var result = await CreateHandler().Handle(
            new UpdatePatchingPolicySettingsCommand(7, PatchingTimeUnit.Days, 1, PatchingTimeUnit.Days, 3, WindowsTargetRelease: " 26h2 "), CancellationToken.None);
        Assert.Equal(("26H2", "26H2"), (existing.WindowsTargetRelease, result.WindowsTargetRelease));

        await CreateHandler().Handle(new UpdatePatchingPolicySettingsCommand(7, PatchingTimeUnit.Days, 1, PatchingTimeUnit.Days, 3), CancellationToken.None);
        Assert.Null(existing.WindowsTargetRelease);
    }

    [Fact]
    public async Task Handle_SwitchesManageWindowsUpdate_AndAMissingValueLeavesItAsItWas()
    {
        var existing = PatchingPolicySettings.Create(7, PatchingTimeUnit.Days, 1, PatchingTimeUnit.Days, 3);
        _repository.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(existing);

        var result = await CreateHandler().Handle(
            new UpdatePatchingPolicySettingsCommand(7, PatchingTimeUnit.Days, 1, PatchingTimeUnit.Days, 3, ManageWindowsUpdate: true), CancellationToken.None);
        Assert.True(existing.ManageWindowsUpdate);
        Assert.True(result.ManageWindowsUpdate);

        // A writer that leaves it out (an older admin UI, the Appearance screen) must not hand Windows Update back to Windows.
        await CreateHandler().Handle(new UpdatePatchingPolicySettingsCommand(7, PatchingTimeUnit.Days, 1, PatchingTimeUnit.Days, 3), CancellationToken.None);
        Assert.True(existing.ManageWindowsUpdate);

        await CreateHandler().Handle(
            new UpdatePatchingPolicySettingsCommand(7, PatchingTimeUnit.Days, 1, PatchingTimeUnit.Days, 3, ManageWindowsUpdate: false), CancellationToken.None);
        Assert.False(existing.ManageWindowsUpdate);
    }

    [Theory]
    [InlineData("26H3")]
    [InlineData("2026H2")]
    [InlineData("version 26H2")]
    [InlineData("H226")]
    public void TheDomainRefusesAReleaseNotInMicrosoftsSpelling(string release) =>
        Assert.Throws<DomainException>(() => PatchingPolicySettings.Create(7, PatchingTimeUnit.Days, 1, PatchingTimeUnit.Days, 3).SetWindowsTargetRelease(release));
}
