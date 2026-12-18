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
