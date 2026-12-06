using Moq;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.PatchingPolicy;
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

    [Fact]
    public async Task Handle_SetsTheDiskCleanup_AndAMissingValueLeavesItAsItWas()
    {
        var existing = PatchingPolicySettings.Create(7, PatchingTimeUnit.Days, 1, PatchingTimeUnit.Days, 3);
        _repository.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(existing);

        // Before anybody saves it: off, with NinjaOne's numbers.
        Assert.Equal(new WindowsDiskCleanupDto(false, 10, true, 15, true, true, 30), WindowsDiskCleanupDto.FromEntity(existing));

        var wanted = new WindowsDiskCleanupDto(true, 20, false, 30, true, false, 60);
        var result = await CreateHandler().Handle(
            new UpdatePatchingPolicySettingsCommand(7, PatchingTimeUnit.Days, 1, PatchingTimeUnit.Days, 3, WindowsDiskCleanup: wanted), CancellationToken.None);
        Assert.Equal(wanted, result.WindowsDiskCleanup);

        // A writer that leaves it out (an older admin UI, the Appearance screen) must not switch the clean-up off, or reset
        // what it may delete.
        await CreateHandler().Handle(new UpdatePatchingPolicySettingsCommand(7, PatchingTimeUnit.Days, 1, PatchingTimeUnit.Days, 3), CancellationToken.None);
        Assert.Equal(wanted, WindowsDiskCleanupDto.FromEntity(existing));
    }

    [Theory]
    [InlineData(0, 15, 30)]
    [InlineData(501, 15, 30)]
    [InlineData(10, 6, 30)]
    [InlineData(10, 15, 6)]
    [InlineData(10, 3651, 30)]
    public void TheDomainRefusesADiskCleanupOutsideItsLimits(int gb, int profileDays, int downloadsDays) =>
        Assert.Throws<DomainException>(() => PatchingPolicySettings.Create(7, PatchingTimeUnit.Days, 1, PatchingTimeUnit.Days, 3)
            .SetWindowsDiskCleanup(true, gb, true, profileDays, true, true, downloadsDays));

    [Fact]
    public void TheDefaultPolicyCarriesTheCleanUpSwitchedOff() =>
        Assert.Equal(new WindowsDiskCleanupDto(false, 10, true, 15, true, true, 30), Kintsugi.Application.PatchingPolicy.PatchingPolicySettingsDto.Default().WindowsDiskCleanup);

    [Theory]
    [InlineData("26H3")]
    [InlineData("2026H2")]
    [InlineData("version 26H2")]
    [InlineData("H226")]
    public void TheDomainRefusesAReleaseNotInMicrosoftsSpelling(string release) =>
        Assert.Throws<DomainException>(() => PatchingPolicySettings.Create(7, PatchingTimeUnit.Days, 1, PatchingTimeUnit.Days, 3).SetWindowsTargetRelease(release));
}
