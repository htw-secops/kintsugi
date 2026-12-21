using MediatR;
using Moq;
using Kintsugi.Application.AiSettings;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.SoftwareTitles;
using Kintsugi.Application.SoftwareTitles.Commands.AssignSoftwareTitle;
using Kintsugi.Application.SoftwareTitles.Commands.CreateSoftwareTitle;
using Kintsugi.Application.SoftwareTitles.Commands.ProhibitApplication;
using Kintsugi.Application.SoftwareTitles.Queries.GetProhibitPreview;
using Kintsugi.Application.SoftwareTitles.Queries.GetSoftware;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Application.UpgradePaths.Commands.StartUpgradePathRefresh;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Tests.Application.SoftwareTitles;

/// <summary>The Applications screen's Prohibit button (IP-1265): the plan per OS, its four refusals, and the POST that
/// creates a Prohibited title and assigns it to every host of the OS.</summary>
public class ProhibitApplicationTests
{
    private const string App = "Example Installation Assistant";

    private readonly SoftwareTestbed _bed = new();
    private readonly Mock<IArtifactSigningService> _signing = new();
    private readonly Mock<ISender> _sender = new();
    private readonly Mock<IAiProviderSettingsResolver> _ai = new();
    private readonly Mock<IAiBudgetService> _budget = new();
    private int _serial;

    public ProhibitApplicationTests()
    {
        _ai.Setup(a => a.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new AiProviderSettings(AiProvider.Anthropic, "sk-test", null, "claude-sonnet-5"));
        _sender.Setup(s => s.Send(It.IsAny<StartUpgradePathRefreshCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StartUpgradePathRefreshResult(true, new UpgradePathRefreshStatusDto(true, DateTimeOffset.UtcNow, null, null)));
        _signing.Setup(s => s.Sign(It.IsAny<string?>())).Returns<string?>(text => "signed:" + text);
        _sender.Setup(s => s.Send(It.IsAny<GetSoftwareQuery>(), It.IsAny<CancellationToken>()))
            .Returns<GetSoftwareQuery, CancellationToken>((q, ct) =>
                new GetSoftwareQueryHandler(_bed.Titles, _bed.Secrets, _bed.Hosts, _bed.Installed, _bed.Failures, _bed.UpgradePaths).Handle(q, ct));
        _sender.Setup(s => s.Send(It.IsAny<CreateSoftwareTitleCommand>(), It.IsAny<CancellationToken>()))
            .Returns<IRequest<SoftwareScreenDto>, CancellationToken>((c, ct) =>
                new CreateSoftwareTitleCommandHandler(_bed.Titles, _bed.Secrets, _bed.UpgradePaths, _signing.Object, _bed.Context, _sender.Object)
                    .Handle((CreateSoftwareTitleCommand)c, ct));
        _sender.Setup(s => s.Send(It.IsAny<AssignSoftwareTitleCommand>(), It.IsAny<CancellationToken>()))
            .Returns<IRequest<SoftwareScreenDto>, CancellationToken>((c, ct) =>
                new AssignSoftwareTitleCommandHandler(_bed.Titles, _bed.Hosts, _bed.Context, _sender.Object)
                    .Handle((AssignSoftwareTitleCommand)c, ct));
    }

    private Host AddHost(string os)
    {
        var host = new Host($"pc-{++_serial + 1}", $"SERIAL-{_serial + 1}", os);
        _bed.Context.Hosts.Add(host);
        _bed.Context.SaveChanges();
        return host;
    }

    /// <summary>The app on <paramref name="host"/> under <paramref name="manager"/> with <paramref name="id"/>, linked to the manager's row.</summary>
    private void Managed(Host host, string manager, string id, string name = App)
    {
        var parent = _bed.Context.InstalledApplications.FirstOrDefault(a => a.HostId == host.Id && a.Name == manager) ?? _bed.Install(manager, null, host);
        var app = new InstalledApplication(host.Id, name, "1.0", id);
        app.SetParent(parent.Id);
        _bed.Context.InstalledApplications.Add(app);
        _bed.Context.SaveChanges();
    }

    private Task<ProhibitPreviewDto> Preview(string name = App) =>
        new GetProhibitPreviewQueryHandler(_bed.Titles, _bed.Hosts, _bed.Installed, _bed.UpgradePaths)
            .Handle(new GetProhibitPreviewQuery(name), CancellationToken.None);

    private Task<SoftwareScreenDto> Prohibit(string name = App, string os = "Windows") =>
        new ProhibitApplicationCommandHandler(_bed.Titles, _bed.Hosts, _bed.Installed, _bed.UpgradePaths, _sender.Object, _ai.Object, _budget.Object)
            .Handle(new ProhibitApplicationCommand(name, os, "admin@example.com"), CancellationToken.None);

    [Fact]
    public async Task Preview_PicksTheManagerGroupWithTheMostHosts_AndCountsTheRestAsOutside()
    {
        var b = AddHost("Windows 11 Pro");
        var c = AddHost("Windows 11 Pro");
        var d = AddHost("Windows 11 Pro");
        Managed(_bed.Host, "winget", "Example.Assistant");
        Managed(b, "winget", "Example.Assistant");
        Managed(c, "winget", "Example.Other");
        _bed.Install(App, null, d); // installed outside any manager
        _bed.Script("Example", "pm:winget", WingetUpgradeScript.Build(), signed: true);

        var option = Assert.Single((await Preview()).Options);

        Assert.Equal(("Windows", 4, "packageManager", "winget", "Example.Assistant"),
            (option.OperatingSystem, option.HostCount, option.Source, option.PackageManager, option.PackageId));
        Assert.Equal((2, 2), (option.CoveredHostCount, option.OutsideHostCount));
        Assert.Null(option.ExistingTitleId);
    }

    [Fact]
    public async Task Preview_ATieGoesToTheOrdinalSmallestIdentifier()
    {
        var b = AddHost("Windows 11 Pro");
        Managed(_bed.Host, "winget", "Zed.App");
        Managed(b, "winget", "Alpha.App");

        Assert.Equal("Alpha.App", Assert.Single((await Preview()).Options).PackageId);
    }

    [Fact]
    public async Task Preview_UsesACustomSource_WhenNoManagerHasIt_WithTheUpgradePathsOwnScriptState()
    {
        _bed.Install(App);
        _bed.Script(App, "Windows", SoftwareTestbed.UpgradeOnlyScript, signed: true);

        var option = Assert.Single((await Preview()).Options);

        Assert.Equal(("custom", null, null, 1, 0), (option.Source, option.PackageManager, option.PackageId, option.CoveredHostCount, option.OutsideHostCount));
        Assert.Equal(SoftwareScriptState.NoActionMode, option.ScriptState);
    }

    [Fact]
    public async Task Preview_ACustomSourceWithNoScript_IsMissing_AndASignedActionScriptIsReady()
    {
        _bed.Install(App);
        Assert.Equal(SoftwareScriptState.Missing, Assert.Single((await Preview()).Options).ScriptState);

        _bed.Script(App, "Windows", SoftwareTestbed.ActionScript, signed: true);
        Assert.Equal(SoftwareScriptState.Ready, Assert.Single((await Preview()).Options).ScriptState);
    }

    [Fact]
    public async Task Preview_AppStore_CannotDriveActions_SoItFallsBackToCustom()
    {
        var mac = AddHost("macOS 15.1");
        Managed(mac, "App Store", "com.example.App");

        var option = Assert.Single((await Preview()).Options);

        Assert.Equal(("macOS", "custom", null), (option.OperatingSystem, option.Source, option.PackageManager));
    }

    [Fact]
    public async Task Preview_OffersEachOsThatHasIt_AndCountsOnlyEndUserHostsThatStillExist()
    {
        var mac = AddHost("macOS 15.1");
        var server = AddHost("Windows Server 2022");
        _bed.Install(App);
        _bed.Install(App, null, mac);
        _bed.Install(App, null, server);
        server.RecordRole(true);
        _bed.Context.SaveChanges();

        var preview = await Preview();

        Assert.Equal(["Windows", "macOS"], preview.Options.Select(o => o.OperatingSystem));
        Assert.All(preview.Options, o => Assert.Equal(1, o.HostCount));
    }

    [Fact]
    public async Task Preview_AnExistingTitle_SetsItsId_AndIsNotARefusal()
    {
        Managed(_bed.Host, "winget", "Example.Assistant");
        var existing = _bed.AddTitle(SoftwareTitle.Create(App, "pm:winget", "winget", "Windows", "Example.Assistant", null, SoftwareMode.Required, [], "admin"));

        var preview = await Preview();

        Assert.Null(preview.Refusal);
        Assert.Equal(existing.Id, Assert.Single(preview.Options).ExistingTitleId);
    }

    [Theory]
    [InlineData("Kintsugi Patching Agent", "Kintsugi cannot remove itself.")]
    [InlineData("kintsugi", "Kintsugi cannot remove itself.")]
    [InlineData("winget", "winget is a package manager; removing it would stop every application under winget patching.")]
    [InlineData("homebrew", "homebrew is a package manager; removing it would stop every application under Homebrew patching.")]
    [InlineData("Nothing Installed Anywhere", "No PC has Nothing Installed Anywhere installed.")]
    public async Task Refusals_AreOnThePreview_AndOnThePost(string name, string refusal)
    {
        if (!name.StartsWith("Nothing")) { _bed.Install(name); } // even installed, the first four refuse

        var preview = await Preview(name);
        Assert.Equal(refusal, preview.Refusal);
        Assert.Empty(preview.Options);

        var ex = await Assert.ThrowsAsync<DomainException>(() => Prohibit(name));
        Assert.Equal(refusal, ex.Message);
        Assert.Empty(_bed.Context.SoftwareTitles);
    }

    [Fact]
    public async Task Post_AnOsWithNoHost_IsRefusedForThatOs()
    {
        _bed.Install(App);

        var ex = await Assert.ThrowsAsync<DomainException>(() => Prohibit(App, "Linux"));

        Assert.Equal($"No Linux PC has {App} installed.", ex.Message);
        Assert.Empty(_bed.Context.SoftwareTitles);
    }

    [Fact]
    public async Task Post_MakesAProhibitedPackageManagerTitle_AssignedToEveryHost_FromTheSession()
    {
        var b = AddHost("Windows 11 Pro");
        Managed(_bed.Host, "winget", "Example.Assistant");
        Managed(b, "winget", "Example.Assistant");

        var screen = await Prohibit();

        var title = _bed.Context.SoftwareTitles.Single();
        Assert.Equal((App, "pm:winget", "winget", "Example.Assistant", SoftwareMode.Prohibited), (title.Name, title.Platform, title.PackageManager, title.PackageId, title.Mode));
        Assert.Null(title.DetectAs);
        Assert.Empty(title.SecretNames);
        Assert.False(title.WaitForPrinters);
        Assert.True(title.AssignedToAllHosts);
        Assert.Equal(("admin@example.com", "admin@example.com"), (title.CreatedBy, title.AssignedBy));
        Assert.Equal("signed:" + title.CanonicalActionText(), title.ActionSignature);
        Assert.Equal(title.Id, Assert.Single(screen.Titles).Id);
        // The action text is the one signature this makes.
        _signing.Verify(s => s.Sign(It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task Post_MakesACustomTitle_WhenNoManagerHasIt()
    {
        _bed.Install(App);

        await Prohibit();

        var title = _bed.Context.SoftwareTitles.Single();
        Assert.Equal((App, "Windows", null, null), (title.Name, title.Platform, title.PackageManager, title.PackageId));
        Assert.True(title.AssignedToAllHosts);
    }

    // IP-1296: the research of a removal-only script starts for a custom title with no script at all, and for nothing
    // else. Re-researching any other state would replace a script (maybe signed) that other hosts rely on.
    private void VerifyResearchStarted(Times times) =>
        _sender.Verify(s => s.Send(It.Is<StartUpgradePathRefreshCommand>(c => c.ApplicationName == App && c.Platform == "Windows"), It.IsAny<CancellationToken>()), times);

    [Fact]
    public async Task Post_ACustomTitleWithNoScript_StartsTheResearch_AndSaysNothingWentWrong()
    {
        _bed.Install(App);

        var screen = await Prohibit();

        VerifyResearchStarted(Times.Once());
        Assert.Null(screen.ResearchNote);
        Assert.Single(_bed.Context.SoftwareTitles);
    }

    [Theory]
    [InlineData(SoftwareTestbed.ActionScript, true)]     // Ready
    [InlineData(SoftwareTestbed.ActionScript, false)]    // Unsigned
    [InlineData(SoftwareTestbed.UpgradeOnlyScript, true)] // NoActionMode
    public async Task Post_ACustomTitleWithAnExistingScript_StartsNoResearch(string script, bool signed)
    {
        _bed.Install(App);
        _bed.Script(App, "Windows", script, signed);

        var screen = await Prohibit();

        _sender.Verify(s => s.Send(It.IsAny<StartUpgradePathRefreshCommand>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Null(screen.ResearchNote);
        Assert.Single(_bed.Context.SoftwareTitles);
    }

    [Fact]
    public async Task Post_APackageManagerTitle_StartsNoResearch_EvenWithNoScriptOnItsBucket()
    {
        Managed(_bed.Host, "winget", "Example.Assistant");
        // No script stored under the winget bucket at all: the plan reads Missing for it.
        Assert.Equal(SoftwareScriptState.Missing, Assert.Single((await Preview()).Options).ScriptState);

        await Prohibit();

        _sender.Verify(s => s.Send(It.IsAny<StartUpgradePathRefreshCommand>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Post_WhenTheBudgetIsReached_StillProhibits_AndSaysResearchDidNotStart()
    {
        _bed.Install(App);
        _budget.Setup(b => b.EnsureWithinBudgetAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new AiBudgetReachedException("The monthly AI budget is reached."));

        var screen = await Prohibit();

        Assert.Single(_bed.Context.SoftwareTitles);
        Assert.Equal("Research for the removal script did not start. The monthly AI budget is reached.", screen.ResearchNote);
        VerifyResearchStarted(Times.Never());
    }

    [Fact]
    public async Task Post_WithNoAiProvider_StillProhibits_AndSaysResearchDidNotStart()
    {
        _bed.Install(App);
        _ai.Setup(a => a.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync((AiProviderSettings?)null);

        var screen = await Prohibit();

        Assert.Single(_bed.Context.SoftwareTitles);
        Assert.Contains("did not start: the AI agent is not configured", screen.ResearchNote);
        VerifyResearchStarted(Times.Never());
    }

    [Fact]
    public async Task Post_WhenAResearchIsAlreadyRunning_StillProhibits_AndSaysSo()
    {
        _bed.Install(App);
        _sender.Setup(s => s.Send(It.IsAny<StartUpgradePathRefreshCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StartUpgradePathRefreshResult(false, new UpgradePathRefreshStatusDto(true, DateTimeOffset.UtcNow, null, null)));

        var screen = await Prohibit();

        Assert.Single(_bed.Context.SoftwareTitles);
        Assert.Equal("Research for the removal script did not start: one is already running for this application.", screen.ResearchNote);
    }

    [Fact]
    public async Task Post_AnExistingTitle_IsAConflict()
    {
        _bed.Install(App);
        await Prohibit();

        await Assert.ThrowsAsync<ConflictException>(() => Prohibit());

        Assert.Single(_bed.Context.SoftwareTitles);
    }

    [Fact]
    public async Task TheRequestCarriesOnlyAnApplicationAndAnOs()
    {
        // No package id, manager, mode or hosts to trust: the POST body has two members, and the plan is recomputed.
        Assert.Equal(["ApplicationName", "OperatingSystem", "RequestedBy"],
            typeof(ProhibitApplicationCommand).GetProperties().Select(p => p.Name).Where(n => n != "EqualityContract").OrderBy(n => n));
        Assert.Equal(["ApplicationName", "OperatingSystem"],
            typeof(Kintsugi.WebApi.Controllers.ProhibitApplicationRequest).GetProperties().Select(p => p.Name).Where(n => n != "EqualityContract").OrderBy(n => n));
        Managed(_bed.Host, "winget", "Planted.Id");
        var plan = Assert.Single((await Preview()).Options);
        Assert.Equal("Planted.Id", plan.PackageId); // came from inventory, not from a client
    }
}
