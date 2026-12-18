using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Persistence.Repositories;
using Kintsugi.Infrastructure.Vulnerabilities;
using Microsoft.EntityFrameworkCore;

namespace Kintsugi.Tests.Infrastructure;

public partial class KevExposureRepositoryTests
{
    [Fact]
    [Trait("Category", "KevPostgreSql")]
    public async Task OriginalApplicationObservationCanProveAPositiveButCannotAuthorizeAPatchOrCloseAClock()
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        db.Remove(db.SoftwareInventoryReceipts.Local.Single());
        const string name = "Browser";
        var clock = new Clock();
        clock.Now = DateTimeOffset.FromUnixTimeSeconds(clock.Now.ToUnixTimeSeconds());
        var first = clock.Now.AddDays(-4);
        var observed = clock.Now.AddHours(-24).AddMinutes(13);
        var app = new InstalledApplication(host.Id, name, "1");
        var a = Assess(db, name, "1");
        db.AddRange(app, Earlier(host, v, first, name), Proven(a, v));
        db.Entry(app).Property(x => x.CreatedAtUtc).CurrentValue = observed;
        var store = Evidence(clock, v, (product, version) => product.Product == "product" && version == "1");

        var current = await Refresh(db, clock, store);
        var finding = Assert.Single(current.Findings);
        Assert.Equal("nvd-kev-observed", finding.EvidenceSource);
        Assert.Null(Assert.Single(finding.Products!).MappingId);
        Assert.Equal(first, finding.FoundAt);
        Assert.Equal(observed.AddDays(1), current.Refresh.ValidUntilUtc);
        Assert.True(current.Refresh.Coverage!.Partial);
        Assert.Equal(1, current.Refresh.Coverage.MissingInventoryDevices);
        Assert.Equal(1, current.Refresh.Coverage.AssessedApplications);
        Assert.Equal(0, current.Refresh.Coverage.AssessedOperatingSystems);

        var negative = await Refresh(db, clock, Evidence(clock, v, (_, _) => false));
        Assert.Equal(1, negative.Refresh.Coverage!.AssessedApplications);
        Assert.Equal(1, negative.Refresh.Coverage.HeldFindings);
        Assert.False(negative.IsCurrent(clock.Now));
        var expired = await Refresh(db, clock, store);
        Assert.Equal(0, expired.Refresh.Coverage!.AssessedApplications);
        Assert.Empty(expired.Findings);
        Assert.Equal(first, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);
        db.Add(Receipt(host));
        var resumed = Assert.Single((await Refresh(db, clock, store)).Managed());
        Assert.Equal(first, resumed.FoundAt);
        Assert.Equal(a.CpeMappingId, Assert.Single(resumed.Products!).MappingId);
    }

    [Theory]
    [InlineData("edited")]
    [InlineData("future")]
    [InlineData("expired")]
    [InlineData("per-user")]
    [InlineData("failed")]
    [InlineData("changed-system")]
    [InlineData("ambiguous")]
    [InlineData("no-index")]
    [InlineData("no-rule")]
    public async Task InadequateOrSupersededRowsCannotReinstateAnOldAssessment(string reason)
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        var clock = new Clock();
        var receipt = db.SoftwareInventoryReceipts.Local.Single();
        if (reason == "failed") receipt.Record(clock.Now, false);
        else if (reason == "changed-system") receipt.RecordOperatingSystem(null, systemChanged: true);
        else db.Remove(receipt);
        var app = new InstalledApplication(host.Id, "Browser", "1", perUserOnly: reason == "per-user");
        var a = Assess(db, app.Name, "1");
        db.AddRange(app, Proven(a, v), Earlier(host, v, clock.Now.AddDays(-4), app.Name));
        if (reason == "edited") app.UpdateVersion("1");
        if (reason is "expired" or "future")
            db.Entry(app).Property(x => x.CreatedAtUtc).CurrentValue = clock.Now.AddHours(reason == "future" ? 1 : -25);
        host.RecordHeartbeat(HostStatus.Online);
        var store = Evidence(clock, v, (_, _) => reason == "ambiguous" ? null : true);
        if (reason == "no-index") store = new KevEvidenceStore();
        if (reason == "no-rule") store.Publish(new(new ScaleIndex(v.CveId, "CVE-2026-12345"), clock.Now, null, null));
        var reading = await Refresh(db, clock, store);
        Assert.Empty(reading.Findings);
        Assert.Equal(0, reading.Refresh.Coverage!.AssessedApplications);
        Assert.Equal(1, reading.Refresh.Coverage.HeldFindings);
        Assert.False(reading.IsCurrent(clock.Now));
    }

    [Theory]
    [InlineData("Mozilla Maintenance Service", "mozilla", "firefox")]
    [InlineData("Microsoft Edge Update", "microsoft", "edge_chromium")]
    [InlineData("Microsoft Edge WebView2 Runtime", "microsoft", "edge_chromium")]
    [InlineData("Teams Machine-Wide Installer", "microsoft", "teams")]
    [InlineData("Microsoft SQL Server 2012 Native Client", "microsoft", "sql_server")]
    [InlineData("Microsoft SQL Server VSS Writer", "microsoft", "sql_server")]
    [InlineData("AcrobatNotificationClient", "adobe", "acrobat")]
    [InlineData("Microsoft.MicrosoftOfficeHub", "microsoft", "office")]
    [InlineData("Microsoft Visual C++ 2008 Redistributable - x64 9.0.1234.1", "microsoft", "visual_c++")]
    [InlineData("Microsoft Visual C++ v14 Redistributabl…", "microsoft", "visual_c++")]
    [InlineData("vcredist140", "microsoft", "visual_c++")]
    [InlineData("vcredist2015", "microsoft", "visual_c++")]
    [InlineData("Zoom Workplace (64-bit)", "zoom", "workplace")]
    [InlineData("Zoom Workplace", "zoom", "workplace")]
    public void ParentVersionsCannotBeAssumedFromComponentNames(string title, string vendor, string product)
    {
        var mapping = CpeMapping.Discover(CpeSubjectKind.Application, title, title);
        mapping.Suggest(vendor, product, CpeSuggestionSource.Ai, null);
        Assert.Throws<DomainException>(() => mapping.Confirm(vendor, product, CpeSuggestionSource.Manual));
        Assert.Null(KevProductIdentity.Resolve(mapping.SubjectKind, mapping.SubjectKey, mapping));
        Assert.Equal(CpeConfidenceLevel.Low,
            CpeConfidence.Assess(title, vendor, product, CpeMappingStatus.Confirmed, CpeSuggestionSource.Ai).Level);
        mapping.Confirm(vendor, "separate_product", CpeSuggestionSource.Manual);
        Assert.True(mapping.IsAssessable);
    }

    [Theory]
    [InlineData("Microsoft Visual C++ 2008 Redistributable - x64 9.0.1234.1", "9.0.1234.1", "microsoft", "visual_c++", "visual_c++_redistributable", "9.0.1234.1")]
    [InlineData("Microsoft Visual C++ v14 Redistributable (x64) - 14.40.33816", "14.40.33816", "microsoft", "visual_c++", "visual_c++_redistributable", "14.40.33816")]
    [InlineData("Zoom Workplace", "6.2.0 (12345)", "zoom", "workplace", "workplace_desktop", "6.2.0")]
    [InlineData("Zoom Workplace (64-bit)", "6.1.0", "zoom", "workplace", "workplace_desktop", "6.1.0")]
    [Trait("Category", "KevPostgreSql")]
    public async Task DesktopEvidenceCannotInheritConflictingProofOrPatchAuthority(
        string name, string version, string vendor, string wrong, string correct, string release)
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var assessment = Assess(db, name, version);
        var mapping = db.CpeMappings.Local.Single();
        db.Entry(mapping).Property(m => m.Vendor).CurrentValue = vendor;
        db.Entry(mapping).Property(m => m.Product).CurrentValue = wrong;
        var clock = new Clock();
        var first = DateTimeOffset.FromUnixTimeSeconds(clock.Now.AddDays(-3).ToUnixTimeSeconds());
        db.AddRange(new InstalledApplication(host.Id, name, version), Proven(assessment, v), Earlier(host, v, first, name));
        var wrongOnly = await Refresh(db, clock, Evidence(clock, v, (product, _) => product.Product == wrong));
        Assert.Empty(wrongOnly.Managed());
        Assert.Equal(1, wrongOnly.Refresh.Coverage!.HeldFindings);
        Assert.Equal(1, wrongOnly.Refresh.Coverage.UnmappedTitles);
        Assert.Equal(1, wrongOnly.Refresh.Coverage.AssessedApplications);
        Assert.Empty(await new VulnerabilityRepository(db).GetAssessmentsDueAsync(10, Ct));
        Assert.Empty(await new VulnerabilityRepository(db).GetKnownExploitedApplicationCveMatchesAsync(Ct));

        var reading = await Refresh(db, clock, Evidence(clock, v,
            (product, installed) => product.Vendor == vendor && product.Product == correct && installed == release));
        var finding = Assert.Single(reading.Managed());
        Assert.Equal(first, finding.FoundAt);
        Assert.Equal(version, finding.Version);
        Assert.Null(Assert.Single(finding.Products!).MappingId);
        Assert.Equal(wrong, (await db.CpeMappings.SingleAsync()).Product);
        Assert.Contains("unmapped", Assert.Single((await Review(db, clock)).Items).Reasons);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "KevPostgreSql")]
    public async Task UnresolvedDesktopCopyCannotLoseItsClockToACleanCopy(bool unresolvedIsPrimary)
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock();
        var first = DateTimeOffset.FromUnixTimeSeconds(clock.Now.AddDays(-3).ToUnixTimeSeconds());
        const string name = "Zoom Workplace", clean = "6.2.0", unknown = "6.2.0 (beta)", affected = "6.1.0 (12345)";
        db.AddRange(new InstalledApplication(host.Id, name, unresolvedIsPrimary ? unknown : clean),
            Earlier(host, v, first, name));
        db.SoftwareInventoryReceipts.Local.Single().Record(clock.Now, true, PackageScan.Omitted,
            [new(name, unresolvedIsPrimary ? clean : unknown, true)], true);
        var store = Evidence(clock, v, (p, version) => p.Product == "workplace_desktop" && version == "6.1.0");
        var held = await Refresh(db, clock, store);
        Assert.Empty(held.Managed());
        Assert.Equal(1, held.Refresh.Coverage!.HeldFindings);
        Assert.Equal(first, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);

        (await db.InstalledApplications.SingleAsync()).UpdateVersion(clean);
        (await db.SoftwareInventoryReceipts.SingleAsync()).Record(clock.Now, true, PackageScan.Omitted,
            [new(name, affected, true)], true);
        var recovered = Assert.Single((await Refresh(db, clock, store)).Managed());
        Assert.Equal(first, recovered.FoundAt);
        Assert.Equal(affected, recovered.Version);
        Assert.Null(Assert.Single(recovered.Products!).MappingId);

        (await db.SoftwareInventoryReceipts.SingleAsync()).Record(clock.Now, true, PackageScan.Omitted,
            [new(name, "6.2.1", true)], true);
        Assert.Empty((await Refresh(db, clock, store)).Managed());
        Assert.Empty(await db.HostKevExposures.ToListAsync());
        Assert.Empty(await db.KevDeviceClocks.ToListAsync());
    }

    [Fact]
    [Trait("Category", "KevPostgreSql")]
    public async Task ConfirmedZoomReleaseUsesItsExactInventoryProofWithoutAuthorizingAnUpdate()
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        const string name = "Zoom Workplace", version = "6.2.0 (12345)";
        var mapping = CpeMapping.Discover(CpeSubjectKind.Application, name, name);
        mapping.Confirm("zoom", "workplace_desktop", CpeSuggestionSource.Manual);
        var assessment = CpeAssessment.Queue(mapping.Id, version);
        assessment.RecordAssessment(1, 1);
        db.AddRange(mapping, assessment, Proven(assessment, v), new InstalledApplication(host.Id, name, version));
        var clock = new Clock();
        var noRule = new KevEvidenceStore();
        noRule.Publish(new(new ScaleIndex(v.CveId, "CVE-2026-12345"), clock.Now, null, null));

        var local = Assert.Single((await Refresh(db, clock, noRule)).Managed());
        Assert.Equal("nvd-cpe", local.EvidenceSource);
        Assert.Equal(version, local.Version);
        Assert.Null(Assert.Single(local.Products!).MappingId);
        var indexed = Assert.Single((await Refresh(db, clock, Evidence(clock, v, (_, ver) => ver == "6.2.0"))).Managed());
        Assert.Equal("nvd-kev", indexed.EvidenceSource);
        Assert.Null(Assert.Single(indexed.Products!).MappingId);
        Assert.Equal(local.FoundAt, indexed.FoundAt);

        // The same release number cannot supply a local proof for a different build.
        (await db.InstalledApplications.SingleAsync()).UpdateVersion("6.2.0 (67890)");
        var different = await Refresh(db, clock, noRule);
        Assert.Empty(different.Managed());
        Assert.Equal(1, different.Refresh.Coverage!.HeldFindings);
        (await db.InstalledApplications.SingleAsync()).UpdateVersion(version);
        Assert.Empty((await Refresh(db, clock, Evidence(clock, v, (_, _) => false))).Managed());
        Assert.Empty(await db.KevDeviceClocks.ToListAsync());
    }

    [Theory]
    [InlineData("microsoft visual c++ 2010  x64 redistributable - 10.0.1234", "10.0.1234", true)]
    [InlineData("microsoft visual c++ 2005 redistributable (x86)", "8.0.1234.0", true)]
    [InlineData("microsoft visual c++ 2015-2022 redistributable (arm64)", "14.1.0", true)]
    [InlineData("microsoft visual c++ v14 redistributable (x64) - 14.1.23", "14.1.23.0", true)]
    [InlineData("microsoft visual c++ v14 redistributable (x64) - 14.1.23", "14.1.23.1", false)]
    [InlineData("microsoft visual c++ 2008 redistributable - x64 9.0.100.17", "9.0.100.20", false)]
    [InlineData("microsoft visual c++ 2015 redistributable (x64)", "12.0.1234", false)]
    [InlineData("microsoft visual c++ v14 redistributable (x64) - 14.0.1234", "14.0.1235", false)]
    [InlineData("microsoft visual c++ v14 redistributable (x64) - 14.0.1234…", "14.0.1234", false)]
    [InlineData("microsoft visual c++ v14 redistributable", "14.1.beta", false)]
    [InlineData("microsoft visual c++ v14 redistributable helper", "14.1.0", false)]
    [InlineData("microsoft visual c++ v14 x64 redistributable (x86)", "14.1.0", false)]
    [InlineData("microsoft visual c++ 2010", "10.0.1234", false)]
    [InlineData("zoom workplace vdi", "6.2.0", false)]
    [InlineData("zoom workplace", "6", false)]
    [InlineData("zoom workplace", "6.2.0.12345", false)]
    [InlineData("zoom workplace", "6.2.0 (beta)", false)]
    [InlineData("zoom workplace", "6.2.0 (12345)", true)]
    [InlineData("zoom workplace", "6.2.0", true)]
    public void DesktopAliasesRequireAnExactProductAndConsistentRuntimeBuild(string title, string version, bool known) =>
        Assert.Equal(known, KevProductIdentity.WindowsComponent(title, version) != null);

    [Theory]
    [InlineData("reset")]
    [InlineData("excluded")]
    [InlineData("no-os")]
    [InlineData("no-apps")]
    [InlineData("other-platform")]
    [InlineData("other-mapping")]
    [InlineData("ambiguous-version")]
    public async Task DesktopInferenceDoesNotOverrideMissingEvidenceOrReviewerChoices(string reason)
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        if (reason != "other-platform") WindowsHost(db, host);
        var clock = new Clock();
        var receipt = db.SoftwareInventoryReceipts.Local.Single();
        if (reason == "no-os") receipt.RecordOperatingSystem(null);
        if (reason == "no-apps") receipt.Record(clock.Now, false);
        const string name = "Zoom Workplace";
        var mapping = CpeMapping.Discover(CpeSubjectKind.Application, name, name);
        if (reason is "reset" or "other-mapping") mapping.Confirm("example", "manual", CpeSuggestionSource.Manual);
        if (reason == "reset") mapping.Reset();
        if (reason == "excluded") mapping.MarkNotApplicable(null);
        db.AddRange(mapping, new InstalledApplication(host.Id, name,
            reason == "ambiguous-version" ? "6.2.0 (beta)" : "6.2.0 (12345)"));
        var reading = await Refresh(db, clock, Evidence(clock, v, (p, _) => p.Product == "workplace_desktop"));
        Assert.Empty(reading.Managed());
        Assert.True(reading.Refresh.Coverage!.Partial);
    }

    [Fact]
    [Trait("Category", "KevPostgreSql")]
    public async Task PreviouslyConfirmedComponentRemainsReviewableButCannotStandInForARealBrowser()
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        var clock = new Clock();
        const string component = "Mozilla Maintenance Service";
        var a = Assess(db, component, "1");
        a.RecordAssessment(1, 1);
        var mapping = db.CpeMappings.Local.Single();
        db.Entry(mapping).Property(m => m.Vendor).CurrentValue = "mozilla";
        db.Entry(mapping).Property(m => m.Product).CurrentValue = "firefox";
        var first = DateTimeOffset.FromUnixTimeSeconds(clock.Now.AddDays(-3).ToUnixTimeSeconds());
        db.AddRange(new InstalledApplication(host.Id, component, "1"), Proven(a, v), Earlier(host, v, first, component));
        var store = Evidence(clock, v, (p, _) => p.Product == "firefox");
        var reading = await Refresh(db, clock, store);
        Assert.Empty(reading.Findings);
        Assert.Equal(1, reading.Refresh.Coverage!.HeldFindings);
        Assert.Equal(0, reading.Refresh.Coverage.AssessedApplications);
        Assert.True(reading.Refresh.Coverage.Partial);
        var repository = new VulnerabilityRepository(db);
        Assert.False(Assert.Single(await repository.GetMappingsAsync(Ct)).IsAssessable);
        Assert.Empty(await repository.GetAssessmentsDueAsync(5, Ct));
        Assert.Equal(0, await repository.CountAssessmentsDueAsync(clock.Now, Ct));
        Assert.Empty(await repository.GetFindingsAsync(true, Ct));
        Assert.Empty(await repository.GetApplicationFindingsAsync(Ct));
        Assert.Empty(await repository.GetKnownExploitedApplicationCveMatchesAsync(Ct));
        Assert.Empty(await repository.GetHostIdsWithAffectedApplicationsAsync(Ct));
        Assert.Empty(await repository.GetAssessmentSummariesAsync(Ct));
        var counts = await repository.GetCountsAsync(Ct);
        Assert.Equal(0, counts.ConfirmedSubjectCount);
        Assert.Equal(1, counts.UnmappedSubjectCount);
        Assert.Equal(0, counts.KnownExploitedCveCount);

        var real = CpeMapping.Discover(CpeSubjectKind.Application, "Firefox", "Firefox");
        real.Confirm("mozilla", "firefox", CpeSuggestionSource.Manual);
        db.AddRange(real, CpeAssessment.Queue(real.Id, "1"), new InstalledApplication(host.Id, "Firefox", "1"));
        var restored = Assert.Single((await Refresh(db, clock, store)).Findings);
        Assert.Equal("Firefox", restored.Product);
        Assert.Equal(real.Id, Assert.Single(restored.Products!).MappingId);
        Assert.Equal(first, restored.FoundAt);
        Assert.Equal(real.Id, Assert.Single(await repository.GetAssessmentsDueAsync(5, Ct)).CpeMappingId);
    }
}
