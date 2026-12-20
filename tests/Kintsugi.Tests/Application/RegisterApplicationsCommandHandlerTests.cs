using Moq;
using Kintsugi.Application.Applications.Commands.RegisterApplications;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Application;

public class RegisterApplicationsCommandHandlerTests
{
    private readonly Mock<IHostRepository> _hostRepository = new();
    private readonly Mock<IInstalledApplicationRepository> _installedApplicationRepository = new();
    private readonly Mock<IInstalledPackageRepository> _installedPackageRepository = new();
    private readonly Mock<IUpgradePathRepository> _upgradePathRepository = new();
    private readonly Mock<IUnitOfWork> _unitOfWork = new();
    private readonly Mock<IPatchFailureRepository> _patchFailureRepository = new();
    private readonly Host _host = new("host-1", "SERIAL-1", "macOS 15.0");

    /// <summary>Where every Homebrew-managed row lives — its manager's own bucket, not the host's
    /// OS bucket and not the old shared "generic" one. See PlatformBucket.ForPackageManager.</summary>
    private static readonly string HomebrewBucket = PlatformBucket.ForPackageManager(PackageManagerCatalog.Homebrew);

    /// <summary>The exact bytes this handler writes for a Homebrew-managed application. Taken from
    /// the builder rather than stubbed, so a test can tell "the row already holds what this build
    /// writes" apart from "the builder has moved on since this row was reviewed" — which are the two
    /// cases the signed-row guard exists to separate.</summary>
    private static readonly string HomebrewScript = HomebrewUpgradeScript.Build();

    public RegisterApplicationsCommandHandlerTests()
    {
        // Moq answers an unstubbed list-returning method with null, not an empty list.
        _patchFailureRepository
            .Setup(r => r.GetOutstandingForHostAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PatchFailure>());
    }

    private RegisterApplicationsCommandHandler CreateHandler() =>
        new(_hostRepository.Object, _installedApplicationRepository.Object, _installedPackageRepository.Object,
            _upgradePathRepository.Object, _unitOfWork.Object,
            new Kintsugi.Application.PatchFailures.PatchFailureReconciler(
                _patchFailureRepository.Object, _installedApplicationRepository.Object, _upgradePathRepository.Object,
                Mock.Of<ISoftwareTitleRepository>(), _hostRepository.Object),
            _patchFailureRepository.Object);

    private void SetUpHost(Host? host)
    {
        _hostRepository.Setup(r => r.GetBySerialNumberAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(host);
        _installedApplicationRepository
            .Setup(r => r.GetByHostIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<InstalledApplication>());
        // No pre-existing rows for any application by default — individual tests override this to
        // exercise the legacy-row cleanup in UpsertPackageManagerUpgradePathsAsync.
        _upgradePathRepository
            .Setup(r => r.GetAllForApplicationAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<UpgradePath>());
        // No already-signed row anywhere with matching script content by default — individual tests
        // override this to exercise the signature-inheritance behavior.
        _upgradePathRepository
            .Setup(r => r.FindExistingSignatureForScriptAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
    }

    [Fact]
    public async Task Handle_WhenNoHostWithThatSerialNumberIsRegistered_ThrowsNotFound()
    {
        _hostRepository.Setup(r => r.GetBySerialNumberAsync("MISSING", It.IsAny<CancellationToken>())).ReturnsAsync((Host?)null);

        await Assert.ThrowsAsync<NotFoundException>(() => CreateHandler().Handle(
            new RegisterApplicationsCommand("MISSING", Array.Empty<ApplicationEntry>()), CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ArchiveProofAndPendingUpdatesBelongToTheExactSourceVersion(bool reversed)
    {
        var host = new Host("test", "s", "Pop!_OS (Linux)", operatingSystemId: "pop", operatingSystemVersionId: "22.04");
        SetUpHost(host);
        PackageEntry[] packages =
        [
            new("pkg", "1.2-0ubuntu1", "dpkg", false, "jammy"),
            new("pkg", "1.2-0Ubuntu1", "dpkg", false),
            new("pkg", "1.2-0ubuntu1", "dpkg", true, "jammy")
        ];
        if (reversed) Array.Reverse(packages);
        var result = await CreateHandler().Handle(new("s", [], packages, true), CancellationToken.None);
        Assert.Equal(2, result.PackageCount);
        _installedPackageRepository.Verify(r => r.ReplaceForHostAsync(host.Id,
            It.Is<IEnumerable<InstalledPackage>>(all =>
                all.Any(p => p.Version == "1.2-0ubuntu1" && p.UbuntuArchive == "jammy" && p.UpdateAvailable == true) &&
                all.Any(p => p.Version == "1.2-0Ubuntu1" && p.UbuntuArchive == null && p.UpdateAvailable == false)),
            It.IsAny<CancellationToken>()));
    }

    [Theory]
    [InlineData("22.04", true, "jammy", "jammy", "jammy")]
    [InlineData("22.04", true, "jammy", null, null)]
    [InlineData("22.04", true, "jammy", "noble", null)]
    [InlineData("22.04", null, "jammy", "jammy", null)]
    [InlineData("22.04", true, "noble", "noble", null)]
    [InlineData("24.04", true, "noble", "noble", "noble")]
    public async Task PackageArchiveMustAgreeAcrossBinariesAndTheHostRelease(string release, bool? complete,
        string first, string? second, string? expected)
    {
        var host = new Host("test", "s", "Pop!_OS (Linux)", operatingSystemId: "pop", operatingSystemVersionId: release);
        SetUpHost(host);
        await CreateHandler().Handle(new("s", [], [new("pkg", "1", "dpkg", UbuntuArchive: first),
            new("pkg", "1", "dpkg", UbuntuArchive: second)], complete), CancellationToken.None);
        _installedPackageRepository.Verify(r => r.ReplaceForHostAsync(host.Id,
            It.Is<IEnumerable<InstalledPackage>>(all => all.Single().UbuntuArchive == expected), It.IsAny<CancellationToken>()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistoricalVersionsHaveTheirOwnBoundsAndDeduplicateToTheLatestObservation(bool reverse)
    {
        var host = new Host("test", "S", "Windows 11 24H2 (26100)", operatingSystemVersionId: "26100.1200");
        SetUpHost(host);
        var now = DateTimeOffset.UtcNow;
        var observed = now.AddHours(-1);
        RecentProfileVersion[] copies =
        [
            new("Browser", "1", now.AddHours(-3)),
            new("Browser", "1", observed),
            new("Browser", "2"),
            new("Editor", "1", now.AddMinutes(5)),
            new("Editor", "2", now.AddHours(-26))
        ];
        if (reverse) Array.Reverse(copies);
        var recent = new RecentUserProfileInventory("26100.1200", now.AddHours(-25), true, copies);
        await CreateHandler().Handle(new("S", [], ApplicationInventoryComplete: true,
            AllUserProfilesScanned: false, RecentUserProfileInventory: recent), CancellationToken.None);
        var call = Assert.Single(_installedPackageRepository.Invocations.Where(i => i.Method.Name == "RecordInventoryAsync"));
        var saved = Assert.IsType<RecentUserProfileInventory>(call.Arguments[6]);
        Assert.False(saved.AllProfilesCovered);
        Assert.Equal(new RecentProfileVersion("Browser", "1", observed), Assert.Single(saved.Applications));
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, null, null)]
    [InlineData(false, true, null)]
    public async Task TheRunningBrowserReadIsKeptOnlyWithACompleteInventoryAndMarksOnlyRunningOnlyCopies(
        bool inventoryComplete, bool? probeComplete, bool? recorded)
    {
        var host = new Host("test", "S", "Windows 11 24H2 (26100)", operatingSystemVersionId: "26100.1200");
        SetUpHost(host);
        await CreateHandler().Handle(new("S", [new ApplicationEntry("Google Chrome", "159.0.8154.108")],
            AdditionalApplicationVersions:
            [
                new("Google Chrome", "150.0.1.1", false),
                new("Google Chrome", "150.0.1.1", false, Running: true),
                new("Google Chrome", "156.0.8078.80", false, Running: true)
            ],
            ApplicationInventoryComplete: inventoryComplete, RunningBrowsersComplete: probeComplete), CancellationToken.None);
        var call = Assert.Single(_installedPackageRepository.Invocations.Where(i => i.Method.Name == "RecordInventoryAsync"));
        Assert.Equal(recorded, (bool?)call.Arguments[8]);
        if (!inventoryComplete) return;
        // An installed copy of a version is not a running-only one; the newer staged build is the primary.
        Assert.Equal(
            [new ReportedApplicationVersion("Google Chrome", "150.0.1.1"), new ReportedApplicationVersion("Google Chrome", "156.0.8078.80", Running: true)],
            Assert.IsAssignableFrom<IReadOnlyList<ReportedApplicationVersion>>(call.Arguments[4]));
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("empty")]
    [InlineData("different-build")]
    [InlineData("stale")]
    [InlineData("future")]
    [InlineData("incomplete")]
    [InlineData("all-live")]
    [InlineData("legacy")]
    [InlineData("invalid")]
    [InlineData("personal")]
    [InlineData("oversized")]
    public async Task HistoricalProfileInventoryIsBoundedAndCannotCreateManagedApplications(string scenario)
    {
        var host = new Host("test", "S", "Windows 11 24H2 (26100)", operatingSystemVersionId: "26100.1200");
        SetUpHost(host);
        var observed = DateTimeOffset.UtcNow.AddHours(scenario switch { "future" => 2, "stale" => -25, _ => -5 });
        var title = scenario switch { "invalid" => "\t", "personal" => "user@example.com", _ => "Browser" };
        var copies = Enumerable.Repeat(new RecentProfileVersion(title, "1"),
            scenario switch { "empty" => 0, "oversized" => 513, _ => 2 }).ToArray();
        var recent = new RecentUserProfileInventory(scenario == "different-build" ? "26200.1200" : "26100.1200",
            observed, true, copies);
        var response = await CreateHandler().Handle(new("S", [],
            ApplicationInventoryComplete: scenario == "legacy" ? null : scenario != "incomplete",
            AllUserProfilesScanned: scenario == "all-live", RecentUserProfileInventory: recent), CancellationToken.None);
        Assert.Equal(0, response.ApplicationCount);
        _installedApplicationRepository.Verify(r => r.AddRangeAsync(It.Is<IEnumerable<InstalledApplication>>(list =>
            list.Any()), It.IsAny<CancellationToken>()), Times.Never);
        _upgradePathRepository.Verify(r => r.AddAsync(It.IsAny<UpgradePath>(), It.IsAny<CancellationToken>()), Times.Never);
        var receipt = Assert.Single(_installedPackageRepository.Invocations.Where(i => i.Method.Name == "RecordInventoryAsync"));
        var saved = (RecentUserProfileInventory?)receipt.Arguments[6];
        if (scenario is not ("valid" or "empty")) { Assert.Null(saved); return; }
        Assert.NotNull(saved);
        Assert.Equal(observed, saved.OldestObservedUtc);
        if (scenario == "empty") Assert.Empty(saved.Applications);
        else Assert.Equal(new RecentProfileVersion("Browser", "1", observed), Assert.Single(saved.Applications));
    }

    [Fact]
    public async Task Handle_OperatingSystemPackages_NeverBecomeInstalledApplications()
    {
        // The requirement in one test. Packages are inventory for the vulnerability assessment
        // and must not appear on the Applications screen — which is enforced by their landing in
        // a different table that nothing reading applications can see.
        SetUpHost(_host);
        List<InstalledApplication>? added = null;
        _installedApplicationRepository
            .Setup(r => r.AddRangeAsync(It.IsAny<IEnumerable<InstalledApplication>>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<InstalledApplication>, CancellationToken>((apps, _) => added = apps.ToList());

        await CreateHandler().Handle(
            new RegisterApplicationsCommand(
                "SERIAL-1",
                new[] { new ApplicationEntry("Firefox", "130.0") },
                new[] { new PackageEntry("openssl", "3.0.2-0ubuntu1.19", "dpkg") }),
            CancellationToken.None);

        Assert.NotNull(added);
        Assert.Equal(new[] { "Firefox" }, added.Select(a => a.Name));
    }

    [Fact]
    public async Task Handle_OperatingSystemPackages_GrowNoUpgradePath()
    {
        // The other half: no upgrade path, so nothing is ever offered to the AI, signed, or run
        // by a patch cycle. apt and dnf stay out of PackageManagerCatalog and this does not
        // change that — see clients/CLAUDE.md.
        SetUpHost(_host);

        await CreateHandler().Handle(
            new RegisterApplicationsCommand(
                "SERIAL-1",
                Array.Empty<ApplicationEntry>(),
                new[] { new PackageEntry("openssl", "3.0.2-0ubuntu1.19", "dpkg") }),
            CancellationToken.None);

        _upgradePathRepository.Verify(
            r => r.AddAsync(It.IsAny<UpgradePath>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_DedupesPackagesSharingOneSourceName()
    {
        // Several binary packages routinely share one source package, and the agent reports
        // source names — so "openssl 3.0.2-0ubuntu1.19" arrives once for the CLI and once for
        // the library.
        SetUpHost(_host);
        List<InstalledPackage>? stored = null;
        _installedPackageRepository
            .Setup(r => r.ReplaceForHostAsync(It.IsAny<Guid>(), It.IsAny<IEnumerable<InstalledPackage>>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, IEnumerable<InstalledPackage>, CancellationToken>((_, packages, _2) => stored = packages.ToList());

        var result = await CreateHandler().Handle(
            new RegisterApplicationsCommand(
                "SERIAL-1",
                Array.Empty<ApplicationEntry>(),
                new[]
                {
                    new PackageEntry("openssl", "3.0.2-0ubuntu1.19", "dpkg"),
                    new PackageEntry("openssl", "3.0.2-0ubuntu1.19", "dpkg"),
                    new PackageEntry("glibc", "2.35-0ubuntu3.8", "dpkg"),
                }),
            CancellationToken.None);

        Assert.NotNull(stored);
        Assert.Equal(2, stored.Count);
        Assert.Equal(2, result.PackageCount);
    }

    [Fact]
    public async Task Handle_WithNoPackagesField_LeavesWhateverIsStoredAlone()
    {
        // Null means "this agent does not report them", which is what macOS, Windows and any
        // Linux agent predating the field send. An empty list would mean "this host has none"
        // and would clear the row — a real difference on a mixed fleet.
        SetUpHost(_host);

        await CreateHandler().Handle(
            new RegisterApplicationsCommand("SERIAL-1", new[] { new ApplicationEntry("Firefox", "130.0") }),
            CancellationToken.None);

        _installedPackageRepository.Verify(
            r => r.ReplaceForHostAsync(It.IsAny<Guid>(), It.IsAny<IEnumerable<InstalledPackage>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Handle_AnExplicitlyCompleteEmptyPackageInventoryClearsIt()
    {
        SetUpHost(_host);

        await CreateHandler().Handle(
            new RegisterApplicationsCommand("SERIAL-1", Array.Empty<ApplicationEntry>(), Array.Empty<PackageEntry>(), PackageInventoryComplete: true),
            CancellationToken.None);

        _installedPackageRepository.Verify(
            r => r.ReplaceForHostAsync(_host.Id, It.IsAny<IEnumerable<InstalledPackage>>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData(null, 5000)]
    [InlineData(false, 0)]
    [InlineData(false, 3)]
    public async Task FailedOrTruncatedPackageInventoryNeverReplacesEarlierPackages(bool? complete, int count)
    {
        SetUpHost(_host);
        var packages = Enumerable.Repeat(new PackageEntry("pkg", "1", "dpkg"), count).ToList();
        await CreateHandler().Handle(new("SERIAL-1", [new("Browser", "1")], packages, complete), CancellationToken.None);

        _installedPackageRepository.Verify(r => r.ReplaceForHostAsync(It.IsAny<Guid>(),
            It.IsAny<IEnumerable<InstalledPackage>>(), It.IsAny<CancellationToken>()), Times.Never);
        _installedPackageRepository.Verify(r => r.RecordInventoryAsync(_host.Id, It.IsAny<DateTimeOffset>(),
            true, PackageScan.Incomplete, It.IsAny<IReadOnlyList<ReportedApplicationVersion>>(), null, null, null, It.IsAny<bool?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("debian", "dpkg", null, PackageScan.Legacy)]
    [InlineData("debian", "rpm", null, PackageScan.Incomplete)]
    [InlineData("debian", "rpm", true, PackageScan.Incomplete)]
    [InlineData("rocky", "dpkg", true, PackageScan.Incomplete)]
    [InlineData("alpine", "apk", true, PackageScan.Complete)]
    public async Task OnlyAttestedNativePackagesCertifyAnInventory(string distro, string source,
        bool? attested, PackageScan expected)
    {
        var host = new Host("test", "SERIAL-1", "Linux", operatingSystemId: distro, operatingSystemVersionId: "12");
        SetUpHost(host);
        var result = await CreateHandler().Handle(new("SERIAL-1", [new("Browser", "1")],
            [new("pkg", "2", source)], attested), CancellationToken.None);

        Assert.Equal(expected == PackageScan.Incomplete ? 0 : 1, result.PackageCount);
        _installedPackageRepository.Verify(r => r.RecordInventoryAsync(host.Id, It.IsAny<DateTimeOffset>(),
            true, expected, It.IsAny<IReadOnlyList<ReportedApplicationVersion>>(), null, null, null, It.IsAny<bool?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task WindowsPublisherEvidenceIsBoundToTheObservedVersionAndInstallationScope()
    {
        var host = new Host("pc", "test", "Windows 11 Pro 24H2 (26100)");
        SetUpHost(host);
        var result = await CreateHandler().Handle(new("test",
            [new("Editor", "2"), new("Reader", "1"), new("Tool", "1"), new("Runtime", "5")],
            AdditionalApplicationVersions: [new("Editor", "2", true), new("Reader", "1", true, "untrusted")],
            ApplicationInventoryComplete: true, ApplicationPublishers:
            [
                new("Editor", "2", false, " Example Ltd. "), new("editor", "2", true, "Second"),
                new("Reader", "1", false, "First"), new("Reader", "1", false, "Second"),
                new("Reader", "1", false, "First"), new("Tool", "1", false, "user@example.org"),
                new("Runtime", "4", false, "Older"), new("Runtime", "5", null, "No scope"),
                new("Runtime", "5", false, "  UnKnOwN  "),
                new("Other", "1", true, "Absent")
            ]), CancellationToken.None);
        Assert.Equal(4, result.ApplicationCount);
        _installedApplicationRepository.Verify(r => r.AddRangeAsync(It.Is<IEnumerable<InstalledApplication>>(rows =>
            rows.Single(a => a.Name == "Editor").Publisher == "Example Ltd." &&
            rows.Where(a => a.Name != "Editor").All(a => a.Publisher == null)), It.IsAny<CancellationToken>()), Times.Once);
        _installedPackageRepository.Verify(r => r.RecordInventoryAsync(host.Id, It.IsAny<DateTimeOffset>(),
            true, PackageScan.Omitted, It.Is<IReadOnlyList<ReportedApplicationVersion>>(rows => rows.Count == 2 &&
                rows[0].Publisher == "Second" && rows[1].Publisher == null), null, null, null, It.IsAny<bool?>(), It.IsAny<CancellationToken>()), Times.Once);
        var app = new InstalledApplication(host.Id, "Editor", "2", publisher: "Example");
        app.UpdateVersion("3");
        Assert.Null(app.Publisher);
    }

    [Theory]
    [InlineData("Windows 11", null, 1)]
    [InlineData("Windows 11", true, 513)]
    [InlineData("macOS", true, 1)]
    public async Task OlderOrOversizedPublisherExtensionsCannotSupplyAnIdentity(string platform, bool? complete, int count)
    {
        var host = new Host("test", "test", platform);
        SetUpHost(host);
        await CreateHandler().Handle(new("test", [new("Editor", "1")], ApplicationInventoryComplete: complete,
            ApplicationPublishers: Enumerable.Repeat(new ApplicationPublisher("Editor", "1", false, "Vendor"), count).ToList()),
            CancellationToken.None);
        _installedApplicationRepository.Verify(r => r.AddRangeAsync(It.Is<IEnumerable<InstalledApplication>>(rows =>
            rows.Single().Publisher == null), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("store")]
    [InlineData("wrong-version")]
    [InlineData("wrong-scope")]
    [InlineData("wrong-name")]
    [InlineData("ambiguous")]
    [InlineData("registry")]
    [InlineData("invalid-publisher")]
    [InlineData("incomplete")]
    [InlineData("legacy")]
    [InlineData("other-os")]
    public async Task WindowsPackageEvidenceRequiresAnIndependentExactVersionAndScope(string reason)
    {
        var host = new Host("pc", "test", reason == "other-os" ? "macOS 15" : "Windows 11 Pro 24H2 (26100)");
        SetUpHost(host);
        var name = reason == "store" ? "Microsoft Store" : "Example.App";
        var families = new List<WindowsPackageFamily>
        {
            new(name, reason == "wrong-version" ? "1.2.3.3" : "1.2.3.4", reason != "wrong-scope", reason switch
            {
                "store" => "Microsoft.WindowsStore_8wekyb3d8bbwe",
                "invalid-publisher" => "Example.App_unsafe/user",
                "wrong-name" => "Example.Other_1111111111111",
                _ => "Example.App_1111111111111"
            })
        };
        if (reason == "ambiguous") families.Add(new(name, "1.2.3.4", true, "Example.App_2222222222222"));
        await CreateHandler().Handle(new("test", [new(name, "1.2.3.4",
                ApplicationIdentifier: reason == "registry" ? "key" : null, PerUserOnly: true)],
            ApplicationInventoryComplete: reason switch { "legacy" => null, "incomplete" => false, _ => true },
            WindowsPackageInventory: new(true, families)), CancellationToken.None);
        var stored = (WindowsPackageInventory?)_installedPackageRepository.Invocations
            .Single(i => i.Method.Name == nameof(IInstalledPackageRepository.RecordInventoryAsync)).Arguments[7];
        if (reason is "legacy" or "incomplete" or "other-os") Assert.Null(stored);
        else if (reason is "valid" or "store")
        {
            Assert.True(stored!.Complete);
            Assert.Equal(families[0].Family.ToLowerInvariant(), Assert.Single(stored.Families).Family);
            _installedApplicationRepository.Verify(r => r.AddRangeAsync(It.Is<IEnumerable<InstalledApplication>>(rows =>
                rows.Single().ApplicationIdentifier == null), It.IsAny<CancellationToken>()), Times.Once);
        }
        else
        {
            Assert.False(stored!.Complete);
            Assert.Empty(stored.Families);
        }
    }

    [Theory]
    [InlineData("families")]
    [InlineData("agent")]
    [InlineData("winget")]
    public async Task DisputedStoreTitleKeepsItsSiblingsAndCannotBeReintroducedByAnotherRow(string reason)
    {
        var host = new Host("workstation", "test", "Windows 11 Pro 24H2 (26100)");
        SetUpHost(host);
        WindowsPackageFamily a = new("Example.App", "1.2.3.4", false, "Example.App_1111111111111");
        WindowsPackageFamily b = new("Example.Other", "1.2.3.4", false, "Example.Other_1111111111111");
        var app = reason == "winget"
            ? new ApplicationEntry(a.Name, a.Version, "winget", @"MSIX\Example.App_1.2.3.4_x64__2222222222222")
            : new ApplicationEntry(a.Name, a.Version);
        await CreateHandler().Handle(new("test", [app, new(b.Name, b.Version)],
            ApplicationInventoryComplete: true, WindowsPackageInventory: new(true, reason == "families"
                ? [a, b, a with { Family = "Example.App_2222222222222" }, a] : [a, b],
                DisputedTitles: reason == "agent" ? [" EXAMPLE.App ", "absent", "example.app"] : null)), CancellationToken.None);
        var stored = (WindowsPackageInventory?)_installedPackageRepository.Invocations
            .Single(i => i.Method.Name == nameof(IInstalledPackageRepository.RecordInventoryAsync)).Arguments[7];
        Assert.False(stored!.Complete);
        Assert.Equal(b.Name, Assert.Single(stored.Families).Name);
        Assert.Equal("example.app", Assert.Single(stored.DisputedTitles!));
        var receipt = new SoftwareInventoryReceipt(host.Id);
        var now = DateTimeOffset.UtcNow;
        receipt.RecordOperatingSystem(now);
        receipt.Record(now, true, windowsPackages: stored);
        Assert.Equal("example.app", Assert.Single(receipt.WindowsPackages()!.DisputedTitles!));
        receipt.Record(now.AddMinutes(1), true, windowsPackages: new(true, [a, b]));
        Assert.Null(receipt.WindowsPackages()!.DisputedTitles);
    }

    [Fact]
    public async Task SignedUserVersionsRoundTripBesideADisputedPrimaryWithoutChangingItsUpgradePath()
    {
        var host = new Host("workstation", "test", "Windows 11 Pro 24H2 (26100)");
        SetUpHost(host);
        const string body = """
            {"serialNumber":"test","applicationInventoryComplete":true,
             "applications":[{"name":"Example.App","version":"3.0.0.0","packageManager":"winget","perUserOnly":true}],
             "windowsPackageInventory":{"complete":false,"families":[],"disputedTitles":["Example.App"],
              "signedUserCopies":[
               {"name":"example.app","version":"2.0.0.0","perUser":true,"family":"example.app_1111111111111"},
               {"name":"Example.App","version":"1.0.0.0","perUser":true,"family":"Example.App_1111111111111"},
               {"name":"Example.App","version":"2.0.0.0","perUser":true,"family":"Example.App_1111111111111"}]}}
            """;
        var command = System.Text.Json.JsonSerializer.Deserialize<RegisterApplicationsCommand>(body,
            System.Text.Json.JsonSerializerOptions.Web)!;
        var result = await CreateHandler().Handle(command, CancellationToken.None);
        Assert.Equal(1, result.ApplicationCount);
        _installedApplicationRepository.Verify(r => r.AddRangeAsync(It.Is<IEnumerable<InstalledApplication>>(rows =>
            rows.Single().Version == "3.0.0.0" && rows.Single().PerUserOnly && rows.Single().ApplicationIdentifier == null),
            It.IsAny<CancellationToken>()), Times.Once);
        Assert.Empty(_upgradePathRepository.Invocations);
        var record = _installedPackageRepository.Invocations
            .Single(i => i.Method.Name == nameof(IInstalledPackageRepository.RecordInventoryAsync));
        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<ReportedApplicationVersion>>(record.Arguments[4]));
        var receipt = new SoftwareInventoryReceipt(host.Id);
        var now = DateTimeOffset.UtcNow;
        receipt.RecordOperatingSystem(now);
        receipt.Record(now, true, windowsPackages: (WindowsPackageInventory?)record.Arguments[7]);
        var stored = receipt.WindowsPackages()!;
        Assert.False(stored.Complete);
        Assert.Empty(stored.Families);
        Assert.Equal("example.app", Assert.Single(stored.DisputedTitles!));
        Assert.Equal(["1.0.0.0", "2.0.0.0"], stored.SignedUserCopies!.Select(row => row.Version).Order());
        Assert.All(stored.SignedUserCopies!, row =>
        {
            Assert.Equal("Example.App", row.Name);
            Assert.True(row.PerUser);
            Assert.Equal("example.app_1111111111111", row.Family);
        });
        receipt.Record(now.AddMinutes(1), true, windowsPackages: new(true, []));
        Assert.Null(receipt.WindowsPackages()!.SignedUserCopies);
    }

    [Theory]
    [InlineData("bound")]
    [InlineData("empty")]
    [InlineData("disputed")]
    [InlineData("signed-id")]
    [InlineData("conflicting-id")]
    [InlineData("registry")]
    [InlineData("other-manager")]
    [InlineData("other-platform")]
    [InlineData("failed")]
    [InlineData("legacy")]
    [InlineData("no-primary")]
    [InlineData("unsupported")]
    [InlineData("same-version")]
    [InlineData("noncanonical")]
    [InlineData("malformed")]
    [InlineData("wrong-scope")]
    [InlineData("no-scope")]
    [InlineData("rejected")]
    [InlineData("disputed-and-claimed")]
    [InlineData("wrong-publisher")]
    [InlineData("oversize")]
    [InlineData("null-item")]
    public async Task SignedVersionsRequireAnExistingTitleAndAnIndependentUserCopy(string test)
    {
        var host = new Host("workstation", "test", test == "other-platform" ? "macOS 15" : "Windows 11 Pro 24H2 (26100)");
        SetUpHost(host);
        WindowsPackageFamily main = new("Example.App", "3.0.0.0", false, "Example.App_1111111111111");
        var copy = main with { Version = "2.0.0.0", PerUser = true };
        var primary = new ApplicationEntry(main.Name, main.Version, test switch
        {
            "signed-id" or "conflicting-id" => "winget", "other-manager" => "Other", _ => null
        }, test switch
        {
            "signed-id" => @"MSIX\Example.App_3.0.0.0_arm64__1111111111111",
            "conflicting-id" => @"MSIX\Example.App_3.0.0.0_arm64__2222222222222",
            "registry" => "key", _ => null
        });
        WindowsPackageFamily item = test switch
        {
            "same-version" => copy with { Version = main.Version },
            "noncanonical" => copy with { Version = "03.0.0.0" },
            "malformed" => copy with { Version = "123456.0.0.0" },
            "wrong-scope" => copy with { PerUser = false },
            "no-scope" => copy with { PerUser = null },
            "wrong-publisher" => copy with { Family = "Example.App_2222222222222" },
            "null-item" => null!,
            _ => copy
        };
        var disputed = test is "disputed" or "disputed-and-claimed" or "conflicting-id" or "registry" or "other-manager";
        var report = new WindowsPackageInventory(!disputed, test switch
        {
            "rejected" => [main with { Version = "4.0.0.0" }],
            "unsupported" or "disputed" or "conflicting-id" or "registry" or "other-manager" => [],
            _ => [main]
        }, DisputedTitles: disputed ? [main.Name] : null,
            SignedUserCopies: test == "empty" ? [] : Enumerable.Repeat(item, test == "oversize" ? 513 : 1).ToArray());
        await CreateHandler().Handle(new("test", test == "no-primary" ? [] : [primary],
            ApplicationInventoryComplete: test switch { "failed" => false, "legacy" => null, _ => true },
            WindowsPackageInventory: report), CancellationToken.None);
        var stored = (WindowsPackageInventory?)_installedPackageRepository.Invocations
            .Single(i => i.Method.Name == nameof(IInstalledPackageRepository.RecordInventoryAsync)).Arguments[7];
        if (test is "other-platform" or "failed" or "legacy") Assert.Null(stored);
        else if (test == "empty")
        {
            Assert.True(stored!.Complete);
            Assert.Empty(stored.SignedUserCopies!);
            Assert.Single(stored.Families);
        }
        else if (test is "bound" or "disputed" or "signed-id")
        {
            Assert.Equal(copy.Version, Assert.Single(stored!.SignedUserCopies!).Version);
            Assert.Equal(!disputed, stored.Complete);
        }
        else
        {
            Assert.False(stored!.Complete);
            Assert.Null(stored.SignedUserCopies);
            if (test == "wrong-publisher")
            {
                Assert.Empty(stored.Families);
                Assert.Equal("example.app", Assert.Single(stored.DisputedTitles!));
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConflictingUserPublishersRejectOnlyThatTitleInEitherOrder(bool reverse)
    {
        var host = new Host("workstation", "test", "Windows 11 Pro 24H2 (26100)");
        SetUpHost(host);
        WindowsPackageFamily a = new("Example.App", "2.0.0.0", true, "Example.App_1111111111111");
        WindowsPackageFamily b = new("Example.Other", "2.0.0.0", true, "Example.Other_1111111111111");
        var rows = new[] { a, b, a with { Version = "1.0.0.0", Family = "Example.App_2222222222222" } };
        if (reverse) Array.Reverse(rows);
        await CreateHandler().Handle(new("test", [new(a.Name, "3.0.0.0"), new(b.Name, "3.0.0.0")],
            ApplicationInventoryComplete: true, WindowsPackageInventory: new(false, [],
                DisputedTitles: [a.Name, b.Name], SignedUserCopies: rows)), CancellationToken.None);
        var stored = (WindowsPackageInventory)_installedPackageRepository.Invocations
            .Single(i => i.Method.Name == nameof(IInstalledPackageRepository.RecordInventoryAsync)).Arguments[7]!;
        Assert.False(stored.Complete);
        Assert.Equal(b.Name, Assert.Single(stored.SignedUserCopies!).Name);
        Assert.Equal(2, stored.DisputedTitles!.Count);
    }

    [Fact]
    public void EarlierPackageFamiliesCannotBeReusedForNewInventoryOrABuildChange()
    {
        var now = DateTimeOffset.UtcNow;
        var r = new SoftwareInventoryReceipt(Guid.NewGuid());
        r.RecordOperatingSystem(now);
        var inventory = new WindowsPackageInventory(true, [new("Example.App", "1.0.0.0", true, "example.app_1111111111111")]);
        r.Record(now, true, windowsPackages: inventory);
        Assert.Equal(inventory.Families.Single(), r.WindowsPackages()!.Families.Single());
        r.Record(now.AddMinutes(1), true);
        Assert.Null(r.WindowsPackages());
        r.Record(now.AddMinutes(2), true, windowsPackages: inventory);
        r.RecordOperatingSystem(now.AddMinutes(3), systemChanged: true);
        Assert.Null(r.WindowsPackages());
    }

    [Theory]
    [InlineData("exact")]
    [InlineData("wrong-code")]
    [InlineData("missing-publisher")]
    [InlineData("placeholder-publisher")]
    [InlineData("wrong-version")]
    [InlineData("other-scope")]
    [InlineData("per-user")]
    [InlineData("shared-code")]
    [InlineData("managed")]
    [InlineData("oversize")]
    [InlineData("absent")]
    public async Task SecondInstallerReadCanOnlyCorroborateOneExistingMachineProduct(string test)
    {
        var host = new Host("workstation", "test", "Windows 11 Pro 24H2 (26100)");
        SetUpHost(host);
        var code = Guid.NewGuid().ToString("B");
        var rows = new List<ApplicationEntry> { new("Editor", "2.0", test == "managed" ? "winget" : null, code,
            PerUserOnly: test == "per-user") };
        if (test == "shared-code") rows.Add(new("Reader", "1.0", ApplicationIdentifier: code));
        var codes = Enumerable.Repeat(test == "wrong-code" ? Guid.NewGuid().ToString("B") : code.ToUpperInvariant(),
            test == "oversize" ? 513 : 1).ToArray();
        await CreateHandler().Handle(new("test", rows, ApplicationInventoryComplete: true,
            ApplicationPublishers: test == "missing-publisher" ? null :
                [new("Editor", test == "wrong-version" ? "2.1" : "2.0", test is "per-user" or "other-scope",
                    test == "placeholder-publisher" ? "None" : "Example")],
            WindowsPackageInventory: new(true, [], test == "absent" ? null : codes)), CancellationToken.None);
        var stored = (WindowsPackageInventory?)_installedPackageRepository.Invocations
            .Single(i => i.Method.Name == nameof(IInstalledPackageRepository.RecordInventoryAsync)).Arguments[7];
        Assert.True(stored!.Complete);
        if (test == "exact") Assert.Equal(code, Assert.Single(stored.InstallerCodes!));
        else Assert.Null(stored.InstallerCodes);
    }

    [Fact]
    public async Task HiddenCopiesAreRecordedWithoutChangingThePatchableApplicationOrRenewingPackages()
    {
        SetUpHost(_host);
        var result = await CreateHandler().Handle(new("SERIAL-1",
            [new("Browser", "150"), new("browser", "145", PerUserOnly: true)],
            AdditionalApplicationVersions: [new("BROWSER", "145", true), new("Browser", "149"), new("Absent", "1")],
            ApplicationInventoryComplete: true, AllUserProfilesScanned: false), CancellationToken.None);

        Assert.Equal(1, result.ApplicationCount);
        _installedApplicationRepository.Verify(r => r.AddRangeAsync(It.Is<IEnumerable<InstalledApplication>>(apps =>
            apps.Single().Version == "150" && !apps.Single().PerUserOnly), It.IsAny<CancellationToken>()), Times.Once);
        _installedPackageRepository.Verify(r => r.RecordInventoryAsync(_host.Id, It.IsAny<DateTimeOffset>(),
            true, PackageScan.Omitted, It.Is<IReadOnlyList<ReportedApplicationVersion>>(items => items.Count == 2 &&
                items[0].Name == "Browser" && items[0].Version == "145" && items[0].PerUser &&
                items[1].Version == "149"), false, null, null, It.IsAny<bool?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task FailedApplicationScanPreservesApplicationsAndCanStillDeliverPackages()
    {
        SetUpHost(_host);
        var result = await CreateHandler().Handle(new("SERIAL-1", [new("Partial", "150")],
            [new("pkg", "2", "dpkg")], true, ApplicationInventoryComplete: false), CancellationToken.None);

        Assert.Equal(1, result.PackageCount);
        Assert.Equal(0, result.ApplicationCount);
        _installedApplicationRepository.Verify(r => r.RemoveRange(It.IsAny<IEnumerable<InstalledApplication>>()), Times.Never);
        _patchFailureRepository.Verify(r => r.GetOutstandingForHostAsync(_host.Id, It.IsAny<CancellationToken>()), Times.Never);
        _installedPackageRepository.Verify(r => r.RecordInventoryAsync(_host.Id, It.IsAny<DateTimeOffset>(),
            false, PackageScan.Complete, It.IsAny<IReadOnlyList<ReportedApplicationVersion>>(), null, null, null, It.IsAny<bool?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void OmittedPackageScanLeavesItsLastCompleteReceiptAlone()
    {
        var receipt = new SoftwareInventoryReceipt(_host.Id);
        var first = DateTimeOffset.UtcNow;
        receipt.Record(first, true, PackageScan.Complete, [new("Browser", "1", true)], false);
        receipt.Record(first.AddHours(1), false, PackageScan.Omitted);
        Assert.True(receipt.PackagesComplete);
        Assert.Equal(first, receipt.PackagesUtc);
        Assert.False(receipt.ApplicationsComplete);
        Assert.Equal(first, receipt.ApplicationsUtc);
        Assert.True(Assert.Single(receipt.AdditionalVersions()).PerUser);
        receipt.Record(first.AddHours(2), true, PackageScan.Incomplete, [], true);
        Assert.False(receipt.PackagesComplete);
        Assert.Equal(first, receipt.PackagesUtc);
        Assert.Empty(receipt.AdditionalVersions());
        Assert.True(receipt.AllUserProfilesScanned);
    }

    [Fact]
    public async Task Handle_RemovesEveryPreviouslyReportedApplicationForThisHost_BeforeAddingTheNewReport()
    {
        var previouslyReported = new List<InstalledApplication> { new(_host.Id, "OldApp", "1.0.0") };
        _hostRepository.Setup(r => r.GetBySerialNumberAsync("SERIAL-1", It.IsAny<CancellationToken>())).ReturnsAsync(_host);
        _installedApplicationRepository.Setup(r => r.GetByHostIdAsync(_host.Id, It.IsAny<CancellationToken>())).ReturnsAsync(previouslyReported);

        await CreateHandler().Handle(
            new RegisterApplicationsCommand("SERIAL-1", new[] { new ApplicationEntry("NewApp", "2.0.0") }), CancellationToken.None);

        _installedApplicationRepository.Verify(r => r.RemoveRange(previouslyReported), Times.Once);
    }

    [Fact]
    public async Task Handle_ReportsBackTheCountOfNewlyAddedApplications_DedupingRepeatedNames()
    {
        SetUpHost(_host);

        var result = await CreateHandler().Handle(
            new RegisterApplicationsCommand("SERIAL-1", new[]
            {
                new ApplicationEntry("Firefox", "128.0"),
                new ApplicationEntry("Firefox", "128.0"), // duplicate name — first one wins
                new ApplicationEntry("Slack", "4.0.0"),
            }),
            CancellationToken.None);

        Assert.Equal(_host.Id, result.HostId);
        Assert.Equal(2, result.ApplicationCount);
    }

    /// The Windows agent flags an application it found only in per-user installs, so the failure
    /// reconciler can refuse to close a failure on a version that moves with whoever is signed in. An
    /// agent that says nothing leaves the row unflagged.
    [Fact]
    public async Task Handle_StoresThePerUserOnlyFlag_AndLeavesAnUnflaggedEntryFalse()
    {
        SetUpHost(_host);
        List<InstalledApplication>? added = null;
        _installedApplicationRepository
            .Setup(r => r.AddRangeAsync(It.IsAny<IEnumerable<InstalledApplication>>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<InstalledApplication>, CancellationToken>((apps, _) => added = apps.ToList());

        await CreateHandler().Handle(
            new RegisterApplicationsCommand("SERIAL-1", new[]
            {
                new ApplicationEntry("Visual Studio Code", "1.91.0", PerUserOnly: true),
                new ApplicationEntry("7-Zip", "24.0"),
                new ApplicationEntry("Teams", "1.7.0", PerUserOnly: false),
            }),
            CancellationToken.None);

        Assert.NotNull(added);
        Assert.True(added!.Single(a => a.Name == "Visual Studio Code").PerUserOnly);
        Assert.False(added.Single(a => a.Name == "7-Zip").PerUserOnly);
        Assert.False(added.Single(a => a.Name == "Teams").PerUserOnly);
    }

    [Fact]
    public async Task Handle_LinksAChildEntryToItsPackageManagersOwnEntity_WhenBothAreInTheSameReport()
    {
        SetUpHost(_host);
        List<InstalledApplication>? added = null;
        _installedApplicationRepository
            .Setup(r => r.AddRangeAsync(It.IsAny<IEnumerable<InstalledApplication>>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<InstalledApplication>, CancellationToken>((apps, _) => added = apps.ToList());

        await CreateHandler().Handle(
            new RegisterApplicationsCommand("SERIAL-1", new[]
            {
                new ApplicationEntry("Homebrew", "4.3.9"),
                new ApplicationEntry("firefox", "128.0", PackageManager: "Homebrew"),
            }),
            CancellationToken.None);

        var homebrew = added!.Single(a => a.Name == "Homebrew");
        var firefox = added!.Single(a => a.Name == "firefox");
        Assert.Equal(homebrew.Id, firefox.ParentApplicationId);
    }

    [Fact]
    public async Task Handle_LeavesAnEntryStandalone_WhenItsClaimedPackageManagerIsNotInTheSameReport()
    {
        SetUpHost(_host);
        List<InstalledApplication>? added = null;
        _installedApplicationRepository
            .Setup(r => r.AddRangeAsync(It.IsAny<IEnumerable<InstalledApplication>>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<InstalledApplication>, CancellationToken>((apps, _) => added = apps.ToList());

        await CreateHandler().Handle(
            new RegisterApplicationsCommand("SERIAL-1", new[] { new ApplicationEntry("firefox", "128.0", PackageManager: "SomeUnreportedManager") }),
            CancellationToken.None);

        Assert.Null(added!.Single().ParentApplicationId);
    }

    [Fact]
    public async Task Handle_SeedsANewUpgradePath_FromAPackageManagerReportedAvailableVersion()
    {
        SetUpHost(_host);
        _upgradePathRepository.Setup(r => r.GetAsync("firefox", HomebrewBucket, It.IsAny<CancellationToken>())).ReturnsAsync((UpgradePath?)null);

        await CreateHandler().Handle(
            new RegisterApplicationsCommand("SERIAL-1", new[]
            {
                new ApplicationEntry("firefox", "128.0", PackageManager: "Homebrew", AvailableVersion: "129.0"),
            }),
            CancellationToken.None);

        // Stored under Homebrew's own bucket (not the host's real OS) and as a Method.Script row
        // (not PackageManagerCommand) — the same shape "Find Upgrade Paths" produces — so this row
        // is findable by the (application, manager-bucket) key and an agent recognizes it as
        // patchable once signed. The script text itself never names "firefox" —
        // it reads --appName at runtime instead (see HomebrewUpgradeScript.Build) — so every other
        // Homebrew-managed application gets this exact same content.
        _upgradePathRepository.Verify(r => r.AddAsync(
            It.Is<UpgradePath>(p => p.ApplicationName == "firefox" && p.Platform == HomebrewBucket && p.LatestVersion == "129.0"
                && p.Method == UpgradeMethod.Script && p.Command == null && p.Script != null
                && !p.Script.Contains("firefox") && p.Script.Contains("brew upgrade \"$APP_NAME\"")
                && p.ApplicationIdentifier == "firefox"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Handle_SeedsTheManagersOwnRow_WithTheSameScriptAsItsApplications_AndNoVersion()
    {
        // The agent reports Homebrew itself with no available version (no manager lists itself in
        // its own outdated report), so this row used to exist only once somebody pressed "Find
        // Upgrade Paths" — and the Applications screen, which shows the manager's script on this row
        // on behalf of every formula under it, read "not checked yet" above rows that plainly had
        // one. LatestVersion is left for the update-check coordinator: a check-in is no place for a
        // call to GitHub.
        SetUpHost(_host);
        _upgradePathRepository.Setup(r => r.GetAsync(It.IsAny<string>(), HomebrewBucket, It.IsAny<CancellationToken>())).ReturnsAsync((UpgradePath?)null);

        await CreateHandler().Handle(
            new RegisterApplicationsCommand("SERIAL-1", new[]
            {
                new ApplicationEntry("Homebrew", "4.6.0", ApplicationIdentifier: "brew"),
                new ApplicationEntry("firefox", "128.0", PackageManager: "Homebrew", AvailableVersion: "129.0"),
            }),
            CancellationToken.None);

        _upgradePathRepository.Verify(r => r.AddAsync(
            It.Is<UpgradePath>(p => p.ApplicationName == "Homebrew" && p.Platform == HomebrewBucket && p.LatestVersion == null
                && p.Method == UpgradeMethod.Script && p.Script == HomebrewScript && p.ApplicationIdentifier == "brew"),
            It.IsAny<CancellationToken>()), Times.Once);
        _upgradePathRepository.Verify(r => r.AddAsync(
            It.Is<UpgradePath>(p => p.ApplicationName == "firefox" && p.Script == HomebrewScript),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Handle_LeavesTheManagersOwnRowsLatestVersionAlone_WhenTheReportCarriesNone()
    {
        // The version the update-check coordinator found from --update-version must survive a
        // check-in that, as every check-in does, knows nothing about it.
        SetUpHost(_host);
        var existing = UpgradePath.Create(
            "Homebrew", HomebrewBucket, UpgradePathStatus.Found, "4.6.1", UpgradeMethod.Script,
            null, null, null, null, null, HomebrewScript, "brew");
        _upgradePathRepository.Setup(r => r.GetAsync("Homebrew", HomebrewBucket, It.IsAny<CancellationToken>())).ReturnsAsync(existing);

        await CreateHandler().Handle(
            new RegisterApplicationsCommand("SERIAL-1", new[] { new ApplicationEntry("Homebrew", "4.6.0", ApplicationIdentifier: "brew") }),
            CancellationToken.None);

        Assert.Equal("4.6.1", existing.LatestVersion);
        _upgradePathRepository.Verify(r => r.AddAsync(It.IsAny<UpgradePath>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_DoesNotSeedARow_ForAStandaloneApplicationThatIsNotAManager()
    {
        // Only a recognized manager's own row is seeded by name; anything else standalone is the
        // AI research scan's to resolve.
        SetUpHost(_host);

        await CreateHandler().Handle(
            new RegisterApplicationsCommand("SERIAL-1", new[] { new ApplicationEntry("Nextcloud", "3.15.0", ApplicationIdentifier: "com.nextcloud.desktopclient") }),
            CancellationToken.None);

        _upgradePathRepository.Verify(r => r.AddAsync(It.IsAny<UpgradePath>(), It.IsAny<CancellationToken>()), Times.Never);
        _upgradePathRepository.Verify(r => r.GetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_InheritsAnExistingSignature_WhenCreatingARow_AndIdenticalScriptContentIsAlreadySigned()
    {
        SetUpHost(_host);
        _upgradePathRepository.Setup(r => r.GetAsync("firefox", HomebrewBucket, It.IsAny<CancellationToken>())).ReturnsAsync((UpgradePath?)null);
        _upgradePathRepository
            .Setup(r => r.FindExistingSignatureForScriptAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("signed:already-reviewed-elsewhere");

        await CreateHandler().Handle(
            new RegisterApplicationsCommand("SERIAL-1", new[]
            {
                new ApplicationEntry("firefox", "128.0", PackageManager: "Homebrew", AvailableVersion: "129.0"),
            }),
            CancellationToken.None);

        _upgradePathRepository.Verify(r => r.AddAsync(
            It.Is<UpgradePath>(p => p.ScriptSignature == "signed:already-reviewed-elsewhere"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Handle_InheritsAnExistingSignature_WhenUpdatingAnUnsignedRow_AndIdenticalScriptContentIsAlreadySigned()
    {
        SetUpHost(_host);
        var existingPath = UpgradePath.Create(
            "firefox", HomebrewBucket, UpgradePathStatus.Found, "127.0", UpgradeMethod.Script,
            null, null, null, null, null, "#!/bin/bash\n...", "firefox");
        _upgradePathRepository.Setup(r => r.GetAsync("firefox", HomebrewBucket, It.IsAny<CancellationToken>())).ReturnsAsync(existingPath);
        _upgradePathRepository
            .Setup(r => r.FindExistingSignatureForScriptAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("signed:already-reviewed-elsewhere");

        await CreateHandler().Handle(
            new RegisterApplicationsCommand("SERIAL-1", new[]
            {
                new ApplicationEntry("firefox", "128.0", PackageManager: "Homebrew", AvailableVersion: "129.0"),
            }),
            CancellationToken.None);

        Assert.Equal("signed:already-reviewed-elsewhere", existingPath.ScriptSignature);
    }

    [Fact]
    public async Task Handle_UpdatesAnExistingUpgradePath_FromAPackageManagerReportedAvailableVersion()
    {
        SetUpHost(_host);
        var existingPath = UpgradePath.Create(
            "firefox", HomebrewBucket, UpgradePathStatus.Found, "127.0", UpgradeMethod.Script,
            null, null, null, null, null, "#!/bin/bash\n...", "firefox");
        _upgradePathRepository.Setup(r => r.GetAsync("firefox", HomebrewBucket, It.IsAny<CancellationToken>())).ReturnsAsync(existingPath);

        await CreateHandler().Handle(
            new RegisterApplicationsCommand("SERIAL-1", new[]
            {
                new ApplicationEntry("firefox", "128.0", PackageManager: "Homebrew", AvailableVersion: "129.0"),
            }),
            CancellationToken.None);

        Assert.Equal("129.0", existingPath.LatestVersion);
        _upgradePathRepository.Verify(r => r.AddAsync(It.IsAny<UpgradePath>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_StoresThePackageManagersUpdateVerdict_OnEachInstalledApplication()
    {
        SetUpHost(_host);
        List<InstalledApplication>? added = null;
        _installedApplicationRepository
            .Setup(r => r.AddRangeAsync(It.IsAny<IEnumerable<InstalledApplication>>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<InstalledApplication>, CancellationToken>((apps, _) => added = apps.ToList())
            .Returns(Task.CompletedTask);

        await CreateHandler().Handle(
            new RegisterApplicationsCommand("SERIAL-1", new[]
            {
                new ApplicationEntry("Flatpak", "1.14.10", ApplicationIdentifier: "flatpak"),
                new ApplicationEntry("Calculator", "49.2", PackageManager: "Flatpak", ApplicationIdentifier: "org.gnome.Calculator", UpdateAvailable: true),
                new ApplicationEntry("GIMP", "2.10.36", PackageManager: "Flatpak", ApplicationIdentifier: "org.gimp.GIMP", UpdateAvailable: false),
            }),
            CancellationToken.None);

        Assert.NotNull(added);
        Assert.Null(added!.Single(a => a.Name == "Flatpak").UpdateAvailable);
        Assert.True(added.Single(a => a.Name == "Calculator").UpdateAvailable);
        Assert.False(added.Single(a => a.Name == "GIMP").UpdateAvailable);
    }

    [Fact]
    public async Task Handle_SeedsANewUpgradePath_FromAPendingUpdateVerdictWithNoVersion()
    {
        // Flatpak on a host with no appstream cache: `remote-ls --updates` names the application and
        // prints no version. The row still has to exist, or the installation is neither counted nor
        // patchable, and it is created with no LatestVersion rather than an invented one.
        SetUpHost(_host);
        var flatpakBucket = PlatformBucket.ForPackageManager(PackageManagerCatalog.Flatpak);
        _upgradePathRepository.Setup(r => r.GetAsync("Calculator", flatpakBucket, It.IsAny<CancellationToken>())).ReturnsAsync((UpgradePath?)null);

        await CreateHandler().Handle(
            new RegisterApplicationsCommand("SERIAL-1", new[]
            {
                new ApplicationEntry("Calculator", "49.2", PackageManager: "Flatpak", ApplicationIdentifier: "org.gnome.Calculator", UpdateAvailable: true),
            }),
            CancellationToken.None);

        _upgradePathRepository.Verify(r => r.AddAsync(
            It.Is<UpgradePath>(p => p.ApplicationName == "Calculator" && p.Platform == flatpakBucket && p.LatestVersion == null
                && p.Method == UpgradeMethod.Script && p.Script == FlatpakUpgradeScript.Build()
                && p.ApplicationIdentifier == "org.gnome.Calculator"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Handle_KeepsAnExistingLatestVersion_WhenTheVerdictArrivesWithoutOne()
    {
        // The row's LatestVersion may have come from the script's own --update-version run against
        // Flathub; a report that knows an update is pending but not which version must not erase it.
        SetUpHost(_host);
        var flatpakBucket = PlatformBucket.ForPackageManager(PackageManagerCatalog.Flatpak);
        var existingPath = UpgradePath.Create(
            "Calculator", flatpakBucket, UpgradePathStatus.Found, "50.0", UpgradeMethod.Script,
            null, null, null, null, null, FlatpakUpgradeScript.Build(), "org.gnome.Calculator");
        _upgradePathRepository.Setup(r => r.GetAsync("Calculator", flatpakBucket, It.IsAny<CancellationToken>())).ReturnsAsync(existingPath);

        await CreateHandler().Handle(
            new RegisterApplicationsCommand("SERIAL-1", new[]
            {
                new ApplicationEntry("Calculator", "49.2", PackageManager: "Flatpak", ApplicationIdentifier: "org.gnome.Calculator", UpdateAvailable: true),
            }),
            CancellationToken.None);

        Assert.Equal("50.0", existingPath.LatestVersion);
        _upgradePathRepository.Verify(r => r.AddAsync(It.IsAny<UpgradePath>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_LeavesAnExistingUpgradePathsScriptSignatureUntouched_OnRepeatRegistration()
    {
        // A signed, patchable row must not flip back to unsigned on the agent's very next check-in.
        // This is the ordinary case — the row holds exactly what this build writes, so there is
        // nothing to replace even before the signed-row guard is considered; the case where the two
        // genuinely differ is the test below.
        SetUpHost(_host);
        var existingPath = UpgradePath.Create(
            "firefox", HomebrewBucket, UpgradePathStatus.Found, "127.0", UpgradeMethod.Script,
            null, null, null, null, null, HomebrewScript, "firefox");
        existingPath.SignScript("signed:already-approved");
        _upgradePathRepository.Setup(r => r.GetAsync("firefox", HomebrewBucket, It.IsAny<CancellationToken>())).ReturnsAsync(existingPath);

        await CreateHandler().Handle(
            new RegisterApplicationsCommand("SERIAL-1", new[]
            {
                new ApplicationEntry("firefox", "128.0", PackageManager: "Homebrew", AvailableVersion: "129.0"),
            }),
            CancellationToken.None);

        Assert.Equal("signed:already-approved", existingPath.ScriptSignature);
    }

    [Fact]
    public async Task Handle_WhenThisBuildWouldWriteADifferentScript_LeavesASignedRowExactlyAsReviewed()
    {
        // The case that matters when a *UpgradeScript.Build body is edited. This handler used to
        // rewrite Script from the builder unconditionally, so a deployment would swap the content of
        // a signed row — content the fleet's agents may be executing right now — with nobody
        // deciding to. A reviewed script survives a server upgrade; only LatestVersion moves. Taking
        // the newer one is TakeServerWrittenScriptCommand's job, pressed by a human.
        const string reviewed = "#!/bin/bash\n# an older revision of the Homebrew script\n";
        SetUpHost(_host);
        var existingPath = UpgradePath.Create(
            "firefox", HomebrewBucket, UpgradePathStatus.Found, "127.0", UpgradeMethod.Script,
            null, null, null, null, null, reviewed, "firefox");
        existingPath.SignScript("signed:over-the-reviewed-revision");
        _upgradePathRepository.Setup(r => r.GetAsync("firefox", HomebrewBucket, It.IsAny<CancellationToken>())).ReturnsAsync(existingPath);

        await CreateHandler().Handle(
            new RegisterApplicationsCommand("SERIAL-1", new[]
            {
                new ApplicationEntry("firefox", "128.0", PackageManager: "Homebrew", AvailableVersion: "129.0"),
            }),
            CancellationToken.None);

        Assert.Equal(reviewed, existingPath.Script);
        Assert.Equal("signed:over-the-reviewed-revision", existingPath.ScriptSignature);
        // The point of the report is still honoured: the manager's own catalog said 129.0.
        Assert.Equal("129.0", existingPath.LatestVersion);
    }

    [Fact]
    public async Task Handle_WhenAnUnsignedRowHoldsAnOlderScript_AndNothingInTheBucketIsReviewed_WritesTheCurrentOne()
    {
        // The other side of it. Nothing is being protected on an unsigned row — no agent will run it
        // — and nothing in the bucket has been reviewed (the default GetSignedPackageManagerScriptAsync
        // setup), so the builder's text is the only candidate: a fixed script reaches it without
        // anyone having to ask, and it is still unsigned afterwards, which is what keeps a human
        // between the new text and the fleet.
        SetUpHost(_host);
        var existingPath = UpgradePath.Create(
            "firefox", HomebrewBucket, UpgradePathStatus.Found, "127.0", UpgradeMethod.Script,
            null, null, null, null, null, "#!/bin/bash\n# an older revision of the Homebrew script\n", "firefox");
        _upgradePathRepository.Setup(r => r.GetAsync("firefox", HomebrewBucket, It.IsAny<CancellationToken>())).ReturnsAsync(existingPath);

        await CreateHandler().Handle(
            new RegisterApplicationsCommand("SERIAL-1", new[]
            {
                new ApplicationEntry("firefox", "128.0", PackageManager: "Homebrew", AvailableVersion: "129.0"),
            }),
            CancellationToken.None);

        Assert.Equal(HomebrewScript, existingPath.Script);
        Assert.Null(existingPath.ScriptSignature);
    }

    [Fact]
    public async Task Handle_SeedsANewRow_WithTheBucketsReviewedScript_NotTheBuildersNewerOne()
    {
        // The bug this rule exists for. Homebrew's bucket runs a reviewed script; then a builder body
        // is edited and deployed; then a host installs a new formula. Seeding that row from the
        // builder gave the bucket a second text — the Upgrade Scripts screen showed two Homebrew
        // entries, 118 applications and 4 — and, since no signature existed for the new bytes, left
        // the 4 unsigned and silently not patching. The new row must join what the bucket already
        // runs, signature included, and patch from its first check-in.
        const string reviewed = "#!/bin/bash\n# the revision the fleet was reviewed on\n";
        SetUpHost(_host);
        _upgradePathRepository.Setup(r => r.GetAsync("newformula", HomebrewBucket, It.IsAny<CancellationToken>())).ReturnsAsync((UpgradePath?)null);
        _upgradePathRepository
            .Setup(r => r.GetSignedPackageManagerScriptAsync(HomebrewBucket, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PackageManagerBucketScript(reviewed, "signed:over-the-reviewed-revision"));
        UpgradePath? added = null;
        _upgradePathRepository
            .Setup(r => r.AddAsync(It.IsAny<UpgradePath>(), It.IsAny<CancellationToken>()))
            .Callback<UpgradePath, CancellationToken>((p, _) => added = p)
            .Returns(Task.CompletedTask);

        await CreateHandler().Handle(
            new RegisterApplicationsCommand("SERIAL-1", new[]
            {
                new ApplicationEntry("newformula", "1.0", PackageManager: "Homebrew", AvailableVersion: "1.1"),
            }),
            CancellationToken.None);

        Assert.NotNull(added);
        Assert.Equal(reviewed, added!.Script);
        Assert.NotEqual(HomebrewScript, added.Script);
        Assert.Equal("signed:over-the-reviewed-revision", added.ScriptSignature);
        // The builder was never consulted for content: the bucket answered.
        _upgradePathRepository.Verify(
            r => r.FindExistingSignatureForScriptAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_RealignsAnUnsignedRow_ToTheBucketsReviewedScript()
    {
        // A row that already got the builder's newer text (seeded before this rule existed, or by a
        // force-recheck) is unsigned, so nothing protects it — and it is the odd one out in a bucket
        // that runs a reviewed script. The next report puts it back with the rest, signed, and the
        // split on the Upgrade Scripts screen heals itself without anyone pressing anything.
        const string reviewed = "#!/bin/bash\n# the revision the fleet was reviewed on\n";
        SetUpHost(_host);
        var strayRow = UpgradePath.Create(
            "firefox", HomebrewBucket, UpgradePathStatus.Found, "127.0", UpgradeMethod.Script,
            null, null, null, null, null, HomebrewScript, "firefox");
        _upgradePathRepository.Setup(r => r.GetAsync("firefox", HomebrewBucket, It.IsAny<CancellationToken>())).ReturnsAsync(strayRow);
        _upgradePathRepository
            .Setup(r => r.GetSignedPackageManagerScriptAsync(HomebrewBucket, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PackageManagerBucketScript(reviewed, "signed:over-the-reviewed-revision"));

        await CreateHandler().Handle(
            new RegisterApplicationsCommand("SERIAL-1", new[]
            {
                new ApplicationEntry("firefox", "128.0", PackageManager: "Homebrew", AvailableVersion: "129.0"),
            }),
            CancellationToken.None);

        Assert.Equal(reviewed, strayRow.Script);
        Assert.Equal("signed:over-the-reviewed-revision", strayRow.ScriptSignature);
        Assert.Equal("129.0", strayRow.LatestVersion);
    }

    [Fact]
    public async Task Handle_ResolvesTheBucketScriptOncePerManager_HoweverManyApplicationsReport()
    {
        // A fresh host reports every Homebrew formula it has in one go. The answer is per bucket, so
        // asking once is enough — and a hundred GroupBy queries on every check-in is not.
        SetUpHost(_host);
        _upgradePathRepository.Setup(r => r.GetAsync(It.IsAny<string>(), HomebrewBucket, It.IsAny<CancellationToken>())).ReturnsAsync((UpgradePath?)null);

        await CreateHandler().Handle(
            new RegisterApplicationsCommand("SERIAL-1", new[]
            {
                new ApplicationEntry("firefox", "128.0", PackageManager: "Homebrew", AvailableVersion: "129.0"),
                new ApplicationEntry("slack", "4.0", PackageManager: "Homebrew", AvailableVersion: "4.1"),
                new ApplicationEntry("zoom", "6.0", PackageManager: "Homebrew", AvailableVersion: "6.1"),
            }),
            CancellationToken.None);

        _upgradePathRepository.Verify(
            r => r.GetSignedPackageManagerScriptAsync(HomebrewBucket, It.IsAny<CancellationToken>()), Times.Once);
        _upgradePathRepository.Verify(r => r.AddAsync(It.IsAny<UpgradePath>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [Fact]
    public async Task Handle_RetiresALegacyPackageManagerCommandRow_StoredUnderTheRealOsPlatform()
    {
        // Reproduces a row this handler used to write before Homebrew moved to a fixed
        // per-manager/Script shape: stored under the host's real OS platform, as
        // PackageManagerCommand. Left in place, it would keep winning GetSummariesAsync's per-host
        // platform lookup (tried before its package-manager fallback) and permanently shadow the
        // correctly-shaped row below.
        SetUpHost(_host);
        var legacyRow = UpgradePath.Create(
            "firefox", "macOS", UpgradePathStatus.Found, "127.0", UpgradeMethod.PackageManagerCommand,
            null, "brew upgrade firefox", null, null, null);
        _upgradePathRepository
            .Setup(r => r.GetAllForApplicationAsync("firefox", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<UpgradePath> { legacyRow });
        _upgradePathRepository.Setup(r => r.GetAsync("firefox", HomebrewBucket, It.IsAny<CancellationToken>())).ReturnsAsync((UpgradePath?)null);

        await CreateHandler().Handle(
            new RegisterApplicationsCommand("SERIAL-1", new[]
            {
                new ApplicationEntry("firefox", "128.0", PackageManager: "Homebrew", AvailableVersion: "129.0"),
            }),
            CancellationToken.None);

        _upgradePathRepository.Verify(r => r.Remove(legacyRow), Times.Once);
        _upgradePathRepository.Verify(r => r.AddAsync(
            It.Is<UpgradePath>(p => p.Platform == HomebrewBucket && p.Method == UpgradeMethod.Script),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Handle_SeedsAWingetRow_UnderWingetsOwnBucket_WithAPowerShellScript()
    {
        SetUpHost(_host);
        var wingetBucket = PlatformBucket.ForPackageManager(PackageManagerCatalog.Winget);
        _upgradePathRepository.Setup(r => r.GetAsync("VLC media player", wingetBucket, It.IsAny<CancellationToken>())).ReturnsAsync((UpgradePath?)null);

        await CreateHandler().Handle(
            new RegisterApplicationsCommand("SERIAL-1", new[]
            {
                new ApplicationEntry("VLC media player", "3.0.20", PackageManager: PackageManagerCatalog.Winget,
                    ApplicationIdentifier: "VideoLAN.VLC", AvailableVersion: "3.0.21"),
            }),
            CancellationToken.None);

        // A separate bucket from Homebrew's, carrying a PowerShell script and the winget package id
        // (not the display name) as its identifier — winget addresses a package by id.
        _upgradePathRepository.Verify(r => r.AddAsync(
            It.Is<UpgradePath>(p => p.Platform == wingetBucket && p.Method == UpgradeMethod.Script
                && p.ApplicationIdentifier == "VideoLAN.VLC" && p.Script != null
                && !p.Script.Contains("#!/bin/bash") && p.Script.Contains("winget upgrade")),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Handle_DoesNotSeedAnUpgradePath_ForAnUnrecognizedPackageManager()
    {
        // There is no script to write for a manager this system doesn't know how to drive —
        // seeding one anyway would previously have written Homebrew's bash script for it.
        SetUpHost(_host);

        await CreateHandler().Handle(
            new RegisterApplicationsCommand("SERIAL-1", new[]
            {
                new ApplicationEntry("some-package", "1.0", PackageManager: "SomeNewManager", AvailableVersion: "1.1"),
            }),
            CancellationToken.None);

        _upgradePathRepository.Verify(r => r.AddAsync(It.IsAny<UpgradePath>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_DoesNotTouchUpgradePaths_ForEntriesReportingNeitherAnAvailableVersionNorAPendingUpdate()
    {
        SetUpHost(_host);

        await CreateHandler().Handle(
            new RegisterApplicationsCommand("SERIAL-1", new[]
            {
                new ApplicationEntry("firefox", "128.0", PackageManager: "Homebrew"),
                // A definite "nothing pending" is not an update to seed a row from either.
                new ApplicationEntry("GIMP", "2.10.36", PackageManager: "Flatpak", ApplicationIdentifier: "org.gimp.GIMP", UpdateAvailable: false),
            }),
            CancellationToken.None);

        _upgradePathRepository.Verify(r => r.GetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_ClosesAnOutstandingFailure_WhenTheNewInventoryShowsTheApplicationAlreadyAtTheAttemptedVersion()
    {
        SetUpHost(_host);
        var failure = PatchFailure.Open(
            _host.Id, "Zoom", "Homebrew", "6.1.0", "6.2.0", "exit 1", DateTimeOffset.UtcNow.AddDays(-1));
        _patchFailureRepository
            .Setup(r => r.GetOutstandingForHostAsync(_host.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PatchFailure> { failure });

        await CreateHandler().Handle(
            new RegisterApplicationsCommand("SERIAL-1", new[] { new ApplicationEntry("Zoom", "6.2.0") }),
            CancellationToken.None);

        Assert.Equal(PatchFailureResolution.FalsePositiveAutoResolved, failure.Resolution);
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }
}
