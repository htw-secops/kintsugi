using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Xml.Linq;
using Kintsugi.Domain.Entities;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Vulnerabilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Kintsugi.Tests.Infrastructure;

public class WingetCatalogueTests
{
    [Theory]
    [InlineData("MSIX\\Example.App_1.2.3.4_x64__abcd1234efg56", true)]
    [InlineData("msix\\EXAMPLE.APP_1.2.3.4_neutral__abcd1234efg56", true)]
    [InlineData("MSIX\\Example.Other_1.2.3.4_x64__abcd1234efg56", false)]
    [InlineData("MSIX\\Example.App_1.2.3.5_x64__abcd1234efg56", false)]
    [InlineData("MSIX\\Example.App_1.2.3.4_arm64_en-US_abcd1234efg56", false)]
    [InlineData("MSIX\\Example.App_1.2.3.4_x64__abcd1234efg5…", false)]
    [InlineData("MSIX\\Example.App_1.2.3.4_x64__abcd1234efg5o", false)]
    [InlineData("MSIX\\Example.App_1.2.3.4_x64__abcd1234efg56_extra", false)]
    [InlineData("MSIX\\Example.App_1.2.3.4_anycpu__abcd1234efg56", false)]
    [InlineData("ARP\\Example.App_1.2.3.4_x64__abcd1234efg56", false)]
    public void FullPackageNameBindsTheExactInstalledVersion(string id, bool valid)
    {
        Assert.Equal(valid ? "example.app_abcd1234efg56" : null,
            WindowsPackageFamily.FromWinget("Example.App", "1.2.3.4", id));
        Assert.False(WindowsPackageFamily.Matches("Example.App", "1.2.3.65536", "example.app_abcd1234efg56"));
        Assert.False(WindowsPackageFamily.Matches("Example.App", "1.2.3.4", "bad"));
    }

    private sealed class DirectoryHandler(byte[] data) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal("https://cdn.winget.microsoft.com/cache/source2.msix", request.RequestUri!.AbsoluteUri);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Content);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) });
        }
    }

    [Fact]
    public async Task SignedMapIsRequiredBeforeOpeningAnyDatabase()
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in new[] { "AppxSignature.p7x", "AppxBlockMap.xml", "AppxManifest.xml", "Public/index.db" })
            {
                using var file = archive.CreateEntry(entry).Open();
                file.Write("not signed"u8);
            }
        }
        var handler = new DirectoryHandler(buffer.ToArray());
        using var http = new HttpClient(handler);
        await Assert.ThrowsAsync<InvalidDataException>(() => new WingetCatalogueClient(http, TimeProvider.System).ReadAsync(default));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public void FileEvidenceCoversEveryByteOnceInOrder()
    {
        const string path = @"Public\index.db";
        var data = new byte[65539];
        data[65538] = 1;
        XNamespace ns = "http://schemas.microsoft.com/appx/2010/blockmap";
        XElement Block(int offset, int count) => new(ns + "Block",
            new XAttribute("Hash", Convert.ToBase64String(SHA256.HashData(data.AsSpan(offset, count)))));
        var file = new XElement(ns + "File", new XAttribute("Name", path), new XAttribute("Size", data.Length),
            Block(0, 65536), Block(65536, 3));
        var map = new XElement(ns + "BlockMap", new XAttribute("HashMethod", "http://www.w3.org/2001/04/xmlenc#sha256"), file);
        WingetCatalogueClient.VerifyFile(map, path, data);
        data[65537]++;
        Assert.Throws<InvalidDataException>(() => WingetCatalogueClient.VerifyFile(map, path, data));
        data[65537]--;
        file.Elements().Last().Remove();
        Assert.Throws<InvalidDataException>(() => WingetCatalogueClient.VerifyFile(map, path, data));
        file.Add(Block(65536, 3), Block(65536, 3));
        Assert.Throws<InvalidDataException>(() => WingetCatalogueClient.VerifyFile(map, path, data));
        Assert.Throws<InvalidOperationException>(() => WingetCatalogueClient.VerifyFile(map, "other.db", data));
    }

    [Fact]
    public void DirectoryReaderAcceptsOnlyCurrentCompleteUnambiguousRelationships()
    {
        var path = Path.GetTempFileName();
        try
        {
            var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            var code = Guid.NewGuid();
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                db.Open();
                using var sql = db.CreateCommand();
                sql.CommandText = """
                    CREATE TABLE metadata(name TEXT PRIMARY KEY, value TEXT NOT NULL);
                    INSERT INTO metadata VALUES ('majorVersion','2'), ('minorVersion','1'), ('lastwritetime',$time);
                    CREATE TABLE packages(rowid INTEGER PRIMARY KEY, id TEXT, name TEXT);
                    WITH RECURSIVE numbers(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM numbers WHERE i<1001)
                      INSERT INTO packages SELECT i, 'Example.App'||i, 'App '||i FROM numbers;
                    CREATE TABLE norm_publishers2(package INT, norm_publisher TEXT);
                    INSERT INTO norm_publishers2 VALUES(1,'example'),(2,'example'),(2,'other');
                    CREATE TABLE productcodes2(package INT, productcode TEXT);
                    INSERT INTO productcodes2 VALUES(1,$code),(1,'not a guid');
                    CREATE TABLE pfns2(package INT, pfn TEXT);
                    INSERT INTO pfns2 VALUES(1,'app_1111111111111'),(2,'app_1111111111111');
                    """;
                sql.Parameters.AddWithValue("$time", now.ToUnixTimeSeconds());
                sql.Parameters.AddWithValue("$code", code.ToString("B"));
                sql.ExecuteNonQuery();
            }
            var directory = WingetCatalogue.Load(path, now, default);
            Assert.Equal(1001, directory.PackageCount);
            Assert.Equal("App 1", directory.Resolve(null, code, null)!.Name);
            Assert.Equal("example", directory.Resolve("example.app1", null, null)!.Publisher);
            Assert.Null(directory.Resolve("example.app2", null, null)!.Publisher);
            Assert.Null(directory.Resolve(null, null, "app_1111111111111"));
            Assert.Null(directory.Resolve("example.app1", null, "app_1111111111111"));
            Assert.Null(directory.Resolve("example.app2", code, null));
            Assert.Throws<InvalidDataException>(() => WingetCatalogue.Load(path, now.AddDays(3), default));
            Assert.Throws<InvalidDataException>(() => WingetCatalogue.Load(path, now.AddMinutes(-1), default));
            Assert.Throws<OperationCanceledException>(() => WingetCatalogue.Load(path, now, new(true)));
        }
        finally { File.Delete(path); }
    }
}

public partial class KevExposureRepositoryTests
{
    [Theory]
    [InlineData("live", 2)]
    [InlineData("also-registry", 2)]
    [InlineData("also-profile", 2)]
    [InlineData("machine-registry", 3)]
    [InlineData("os-stale", 1)]
    [InlineData("apps-stale", 1)]
    [InlineData("apps-failed", 1)]
    [InlineData("build-changed", 1)]
    [InlineData("other-platform", 1)]
    [InlineData("newer-legacy-report", 1)]
    public async Task SignedUserCopyRequiresCurrentWindowsReceiptsAndCountsOncePerVersionAndScope(string variant, int total)
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        if (variant != "other-platform") WindowsHost(db, host);
        var clock = new Clock();
        var receipt = db.SoftwareInventoryReceipts.Local.Single();
        var now = clock.Now;
        var name = "Example.App";
        var first = now.AddDays(-4);
        db.AddRange(new InstalledApplication(host.Id, name, "3.0.0.0", perUserOnly: true),
            Earlier(host, v, first, name, "nvd-kev-auto"));
        var row = new WindowsPackageFamily(name, "2.0.0.0", true, "example.app_1111111111111");
        receipt.RecordOperatingSystem(variant == "os-stale" ? now.AddDays(-2) : now);
        receipt.Record(variant == "apps-stale" ? now.AddDays(-2) : now, true,
            additionalVersions: variant is "also-registry" or "machine-registry"
                ? [new("EXAMPLE.APP", row.Version, variant == "also-registry")] : null,
            allUserProfilesScanned: variant != "also-profile",
            recentProfiles: variant == "also-profile" ? new("26100.1200", now.AddHours(-3), false,
                [new("example.app", row.Version)]) : null,
            windowsPackages: new(false, [], DisputedTitles: [name], SignedUserCopies: [row]));
        if (variant == "apps-failed") receipt.Record(now, false);
        if (variant == "build-changed") receipt.RecordOperatingSystem(now, systemChanged: true);
        if (variant == "newer-legacy-report") receipt.Record(now, true, allUserProfilesScanned: true);
        var store = await WithApplications(clock, RuleFor(v.CveId, "unrelated:product"));
        var reading = await Refresh(db, clock, store);
        var coverage = reading.Refresh.Coverage!;
        Assert.True(coverage.Partial);
        Assert.Equal(total, coverage.Applications);
        Assert.Equal(total, coverage.ScreenedApplications);
        Assert.Equal(total > 1 ? 1 : 0, coverage.ApplicationsWithoutRule);
        Assert.Equal(coverage.ApplicationsWithoutRule, coverage.AssessedApplications);
        Assert.Equal(1, coverage.HeldFindings);
        Assert.Empty(reading.Managed());
        Assert.Equal(first, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);
        Assert.Empty(await db.CpeMappings.ToListAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "KevPostgreSql")]
    public async Task SignedUserFindingCannotAuthoriseAPatchOrClearADisputedPrimaryClock(bool userVersionStillInstalled)
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock();
        var first = DateTimeOffset.FromUnixTimeSeconds(clock.Now.AddDays(-4).ToUnixTimeSeconds());
        const string name = "Example.App";
        const string family = "example.app_1111111111111";
        db.AddRange(new InstalledApplication(host.Id, name, "4.0.0.0"), Earlier(host, v, first, name));
        Assess(db, name, "4.0.0.0");
        var store = await WithApplications(clock, RuleFor(v.CveId, "example:product"));
        WindowsPackageInventory Disputed(string version) =>
            new(false, [], DisputedTitles: [name], SignedUserCopies: [new(name, version, true, family)]);
        db.SoftwareInventoryReceipts.Local.Single().Record(clock.Now, true, allUserProfilesScanned: true,
            windowsPackages: Disputed("2.0.0.0"));
        var reading = await Refresh(db, clock, store);
        var finding = Assert.Single(reading.Managed());
        Assert.Equal(first, finding.FoundAt);
        Assert.Equal("2.0.0.0", finding.Version);
        var proof = Assert.Single(finding.Products!);
        Assert.True(proof.PerUser);
        Assert.True(proof.SignedUserCopy);
        Assert.Null(proof.MappingId);
        Assert.Equal("4.0.0.0", (await db.InstalledApplications.SingleAsync()).Version);

        // An older agent can still report a clean primary and all profiles.
        // It cannot observe the additional signed versions. Neither can a failed scan.
        foreach (var weak in new WindowsPackageInventory?[]
        {
            new(true, [new(name, "4.0.0.0", false, family)]), null, new(false, [], SignedUserCopies: [])
        })
        {
            (await db.SoftwareInventoryReceipts.SingleAsync()).Record(clock.Now, true, allUserProfilesScanned: true,
                windowsPackages: weak);
            var partial = await Refresh(db, clock, store);
            Assert.Empty(partial.Managed());
            Assert.Equal(1, partial.Refresh.Coverage!.HeldFindings);
            Assert.Contains("missing_store", Assert.Single((await Review(db, clock)).Items).Reasons);
            Assert.Equal(first, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);
        }

        // A clean second version leaves the uncorroborated primary open.
        (await db.SoftwareInventoryReceipts.SingleAsync()).Record(clock.Now, true, allUserProfilesScanned: true,
            windowsPackages: Disputed("3.0.0.0"));
        var unresolved = await Refresh(db, clock, store);
        Assert.Empty(unresolved.Managed());
        Assert.Equal(1, unresolved.Refresh.Coverage!.HeldFindings);
        Assert.Equal(first, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);

        // Explicitly observing only fixed builds or a removal allows the clock to retire.
        (await db.SoftwareInventoryReceipts.SingleAsync()).Record(clock.Now, true, allUserProfilesScanned: true,
            windowsPackages: new(true, [new(name, "4.0.0.0", false, family)],
                SignedUserCopies: userVersionStillInstalled ? [new(name, "3.0.0.0", true, family)] : []));
        var clean = await Refresh(db, clock, store);
        Assert.Empty(clean.Managed());
        Assert.Equal(0, clean.Refresh.Coverage!.HeldFindings);
        Assert.Empty(await db.KevDeviceClocks.ToListAsync());
    }

    [Theory]
    [InlineData("linked", 2)]
    [InlineData("no-id", 1)]
    [InlineData("other-host", 0)]
    [InlineData("wrong-scope", 1)]
    [InlineData("conflicting-family", 1)]
    [InlineData("rejected-family", 1)]
    [InlineData("sibling-dispute", 2)]
    [InlineData("version-disagreement", 1)]
    [InlineData("unlinked", 0)]
    [InlineData("other-manager", 0)]
    [InlineData("other-platform", 0)]
    [Trait("Category", "KevPostgreSql")]
    public async Task PackageAndManagerAreSeparateEvidenceBoundToThisHost(string variant, int expected)
    {
        // The intentionally cross-host fixture needs a real second host for the FK.
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        if (variant != "other-platform") WindowsHost(db, host);
        var clock = new Clock();
        // A held clock came from PostgreSQL, whose precision is microseconds.
        // Exercise a finer .NET system clock on every runner, including macOS.
        var observed = DateTimeOffset.FromUnixTimeSeconds(clock.Now.ToUnixTimeSeconds()).AddMicroseconds(290_005);
        var old = observed.AddDays(-5);
        clock.Now = observed.AddTicks(9);
        var parent = host.Id;
        if (variant == "other-host")
        {
            var other = new Host("other", "other-serial", "Windows 11 Pro 24H2 (26100)");
            db.Add(other);
            parent = other.Id;
        }
        var name = variant == "other-manager" ? "Unmanaged" : "winget";
        var manager = new InstalledApplication(parent, name, "1.5.0", variant == "no-id" ? null : name);
        var app = new InstalledApplication(host.Id, "Example.App", variant == "version-disagreement" ? "1.2.3.5" : "1.2.3.4",
            @"MSIX\Example.App_1.2.3.4_arm64__abcd1234efg56", perUserOnly: variant == "wrong-scope");
        if (variant != "unlinked") app.SetParent(manager.Id);
        if (variant == "conflicting-family")
            db.SoftwareInventoryReceipts.Local.Single().Record(clock.Now, true, allUserProfilesScanned: true,
                windowsPackages: new(true, [new(app.Name, app.Version, false, "Example.App_1111111111111")]));
        if (variant is "rejected-family" or "sibling-dispute")
            db.SoftwareInventoryReceipts.Local.Single().Record(clock.Now, true, allUserProfilesScanned: true,
                windowsPackages: new(false, [], DisputedTitles: [variant == "rejected-family" ? "example.app" : "example.other"]));
        db.AddRange(manager, app, Earlier(host, v, old, app.Name, "nvd-kev-auto"));
        var store = await WithApplications(clock, RuleFor(v.CveId, "microsoft:app_installer"));
        var reading = await Refresh(db, clock, store);
        Assert.Equal(observed, reading.Refresh.SyncedAtUtc);
        var coverage = reading.Refresh.Coverage!;
        Assert.Equal(expected, coverage.ApplicationsWithoutRule);
        Assert.Equal(expected, coverage.Applications - coverage.UnidentifiedApplications);
        Assert.Equal(1, coverage.HeldFindings);
        Assert.Equal(old, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);
        Assert.Empty(reading.Managed());
        Assert.Empty(await db.CpeMappings.ToListAsync());
    }

    [Fact]
    public async Task AppxBuildIsNeverInterpretedAsTheReleaseOfASimilarlyNamedProduct()
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock();
        db.Add(new InstalledApplication(host.Id, "Editor", "1.2.3.4", publisher: "Example"));
        db.SoftwareInventoryReceipts.Local.Single().Record(clock.Now, true, allUserProfilesScanned: true,
            windowsPackages: new(true, [new("Editor", "1.2.3.4", false, "Editor_abcd1234efg56")]));
        var store = await WithApplications(clock, RuleFor(v.CveId, "example:editor"));
        var reading = await Refresh(db, clock, store);
        Assert.Empty(reading.Managed());
        Assert.Equal(0, reading.Refresh.Coverage!.AssessedApplications);
        Assert.Contains(v.CveId, Assert.Single((await Review(db, clock)).Items).CandidateCves);
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("no-proof", false)]
    [InlineData("title-version", false)]
    [InlineData("short-conflict", false)]
    [InlineData("directory-conflict", false)]
    [InlineData("short-match", true)]
    [InlineData("not-a-version", true)]
    [InlineData("wrong-product", false)]
    [InlineData("other-scope", false)]
    [InlineData("no-publisher", false)]
    [InlineData("later-report", false)]
    [InlineData("pending-cve", false)]
    public async Task InstallerEvidenceIsLimitedToOneReceiptAndNeverClosesAnExistingExposure(string variant, bool checkedIdentity)
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock();
        var code = Guid.NewGuid().ToString("B");
        var name = variant switch
        {
            "title-version" => "Reader 1.2.0",
            "short-conflict" or "short-match" or "directory-conflict" => "Reader 1.2",
            "not-a-version" => "Reader 1..2",
            _ => "Reader"
        };
        var version = variant switch { "short-conflict" or "directory-conflict" => "1.3", "short-match" => "1.2", _ => "1.2.3" };
        var first = clock.Now.AddDays(-4);
        db.AddRange(new InstalledApplication(host.Id, name, version, code, perUserOnly: variant == "other-scope",
                publisher: variant == "no-publisher" ? null : "Example Inc."),
            Earlier(host, v, first, name, "nvd-kev-auto"));
        var receipt = db.SoftwareInventoryReceipts.Local.Single();
        receipt.Record(clock.Now.AddMinutes(-2), true, allUserProfilesScanned: true,
            windowsPackages: new(true, [], variant == "no-proof" ? null :
                [variant == "wrong-product" ? Guid.NewGuid().ToString("B") : code]));
        if (variant == "later-report") receipt.Record(clock.Now, true, allUserProfilesScanned: true);
        var store = await WithApplications(clock, RuleFor(v.CveId, variant == "pending-cve" ? "other:reader" : "other:editor"));
        if (variant == "directory-conflict")
        {
            var directory = new WingetCatalogue(clock.Now);
            directory.Add(new("Example.Reader", name, "example"), [Guid.Parse(code)], []);
            store.Publish(store.Current with { Winget = directory });
        }
        var reading = await Refresh(db, clock, store);
        Assert.Empty(reading.Managed());
        var coverage = reading.Refresh.Coverage!;
        Assert.True(coverage.Partial);
        Assert.Equal(checkedIdentity ? 1 : 0, coverage.ApplicationsWithoutRule);
        Assert.Equal(coverage.AssessedApplications, coverage.ApplicationsWithoutRule);
        Assert.Equal(1, coverage.HeldFindings);
        Assert.Equal(first, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);
        Assert.Empty(await db.CpeMappings.ToListAsync());
    }

    [Theory]
    [InlineData("linked")]
    [InlineData("msi")]
    [InlineData("signed")]
    [InlineData("wrong-title")]
    [InlineData("wrong-publisher")]
    [InlineData("expired")]
    [InlineData("per-user")]
    [InlineData("unlinked")]
    [InlineData("future")]
    [InlineData("conflict")]
    [InlineData("installer-only")]
    [InlineData("unknown-version")]
    [InlineData("unresolved-advisory")]
    [InlineData("failed-store")]
    public async Task IndependentPackageIdentityNeverGrantsPatchAuthorityOrClearsAClock(string source)
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock();
        var first = clock.Now.AddDays(-3);
        var code = Guid.NewGuid();
        var version = source == "unknown-version" ? "unknown" : "1.2.3.4";
        var title = source == "wrong-title" ? "Example Editor Add-in" : "Example.Editor";
        var publisher = source switch { "wrong-publisher" => "Other", "installer-only" => "Example", _ => null };
        var manager = new InstalledApplication(host.Id, "winget", "1.20.0");
        var app = new InstalledApplication(host.Id, title, version, source switch
        {
            "msi" or "conflict" or "installer-only" => code.ToString("B"),
            "signed" or "failed-store" => null, _ => "Example.Editor"
        }, perUserOnly: source == "per-user", publisher: publisher);
        if (source is not ("unlinked" or "msi" or "conflict" or "installer-only" or "signed" or "failed-store"))
        {
            db.Add(manager);
            app.SetParent(manager.Id);
        }
        if (source is "signed" or "failed-store")
            db.SoftwareInventoryReceipts.Local.Single().Record(clock.Now, true, allUserProfilesScanned: true,
                windowsPackages: source == "signed" ? new(true, [new(title, version, false, "example.editor_1111111111111")]) : new(false, []));
        db.AddRange(app, Earlier(host, v, first, title, "nvd-kev-auto"));
        var directory = new WingetCatalogue(source switch
        {
            "expired" => clock.Now.AddDays(-3), "future" => clock.Now.AddHours(1), _ => clock.Now
        });
        directory.Add(new("Example.Editor", "Example.Editor", "example"), [code], []);
        if (source == "conflict") directory.Add(new("Example.Reader", "Reader", "example"), [code], []);
        if (source == "unresolved-advisory")
            v.ApplyKevEntry(clock.Now.AddDays(-4), null, false, null, null, "Example", title);
        var store = await WithApplications(clock, RuleFor(v.CveId, "unrelated:product"));
        if (source != "installer-only") store.Publish(store.Current with { Winget = directory });
        var reading = await Refresh(db, clock, store);
        var coverage = reading.Refresh.Coverage!;
        var checkedByIdentity = source is "linked" or "msi" or "signed";
        Assert.Equal(checkedByIdentity ? 1 : 0, coverage.ApplicationsWithoutRule);
        Assert.Equal(0, coverage.AssessedApplications - coverage.ApplicationsWithoutRule);
        var known = checkedByIdentity || source is "installer-only" or "unknown-version" or "unresolved-advisory";
        Assert.Equal(known ? 1 : 0, coverage.Applications - coverage.UnidentifiedApplications);
        Assert.True(coverage.Partial);
        Assert.Equal(1, coverage.HeldFindings);
        Assert.Equal(first, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);
        Assert.Empty(reading.Managed());
        Assert.Empty(await db.CpeMappings.ToListAsync());
        var review = Assert.Single((await Review(db, clock)).Items);
        Assert.Equal(known, review.Reasons.Contains("package_rule"));
        Assert.Equal(source == "failed-store", review.Reasons.Contains("missing_store"));
    }

    [Fact]
    [Trait("Category", "KevPostgreSql")]
    public async Task InstalledMsiCanDisambiguateAnExactProductOnlyWhilePublicProofIsCurrent()
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock();
        var code = Guid.NewGuid();
        var store = await WithApplications(clock, RuleFor(v.CveId, "example:editor", "other:editor"));
        var directory = new WingetCatalogue(clock.Now.AddDays(-3).AddMinutes(14));
        directory.Add(new("Example.Editor", "Editor", "example"), [code], []);
        store.Publish(store.Current with { Winget = directory });
        db.Add(new InstalledApplication(host.Id, "Editor", "1.2", code.ToString("B")));
        var first = Assert.Single((await Refresh(db, clock, store)).Managed());
        Assert.Null(Assert.Single(first.Products!).MappingId);
        Assert.Equal("nvd-kev-auto", first.EvidenceSource);
        clock.Now += TimeSpan.FromMinutes(10);
        var expired = await Refresh(db, clock, store);
        Assert.Empty(expired.Managed());
        Assert.Equal(1, expired.Refresh.Coverage!.HeldFindings);
        Assert.Equal(first.FoundAt, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);
    }
}
