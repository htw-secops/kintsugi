using Moq;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Vulnerabilities.Commands.RunVulnerabilityAssessment;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Application.Vulnerabilities;

/// <summary>
/// The package stage upserts each CVE once per <b>batch</b>, not once per package.
/// </summary>
/// <remarks>
/// <para>
/// It has to, because the save is per batch. <c>UpsertCveRowsAsync</c> asks the database whether a
/// CVE row exists, and a query cannot see rows the current transaction has added and not yet
/// saved — so called once per package, two packages in one batch sharing a CVE nobody had seen
/// before each created a <c>Vulnerability</c> for it, the second broke the unique index on
/// <c>CveId</c>, and the whole batch's save failed with "An error occurred while saving the entity
/// changes."
/// </para>
/// <para>
/// The shape is the ordinary one rather than an edge case: the same source package at two
/// installed versions is two triples in one ecosystem's batch sharing nearly all of its CVEs, and
/// on a first run every CVE is new. It was three identical messages on the settings screen.
/// </para>
/// </remarks>
public class AssessPackagesCveUpsertTests
{
    private readonly Mock<IVulnerabilitySettingsProvider> _settingsProvider = new();
    private readonly Mock<IVulnerabilitySettingsRepository> _settingsRepository = new();
    private readonly Mock<IVulnerabilityRepository> _repository = new() { DefaultValue = DefaultValue.Empty };
    private readonly Mock<IKevCatalogClient> _kevCatalogClient = new();
    private readonly Mock<INvdClient> _nvdClient = new() { DefaultValue = DefaultValue.Empty };
    private readonly Mock<IOsvClient> _osvClient = new() { DefaultValue = DefaultValue.Empty };
    private readonly Mock<IInstalledPackageRepository> _packageRepository = new() { DefaultValue = DefaultValue.Empty };
    private readonly Mock<ICpeSuggestionClient> _cpeSuggestionClient = new() { DefaultValue = DefaultValue.Empty };
    private readonly Mock<IAiAgentSettingsRepository> _aiAgentSettingsRepository = new() { DefaultValue = DefaultValue.Empty };
    private readonly Mock<IUnitOfWork> _unitOfWork = new();
    private readonly Mock<IVulnerabilityRunProgress> _progress = new();

    private readonly List<Vulnerability> _added = new();

    public AssessPackagesCveUpsertTests()
    {
        _settingsProvider
            .Setup(s => s.GetAsync(It.IsAny<CancellationToken>()))
            // AutoSuggestCpes off, so nothing but the package stage does any work here.
            .ReturnsAsync(new VulnerabilitySettingsSnapshot(true, null, 24, 250, 4000, false, null, null));

        // Keep an unrelated valid listing so a clean package run can succeed independently.
        var listed = Vulnerability.Create("CVE-2026-9999");
        _kevCatalogClient
            .Setup(c => c.GetCatalogAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new KevCatalog("2026.12.15", new DateTimeOffset(2026, 12, 15, 0, 0, 0, TimeSpan.Zero),
                [new KevEntry(listed.CveId, null, null, null, null, null, false, null, null)]));

        // The database's answer, which is what the handler sees: rows added in this batch and not
        // yet saved are invisible to it, exactly as a real query is.
        _repository
            .Setup(r => r.GetVulnerabilitiesByCveIdAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, Vulnerability>(StringComparer.OrdinalIgnoreCase));
        _repository.Setup(r => r.GetVulnerabilitiesByCveIdAsync(
            It.Is<IReadOnlyCollection<string>>(ids => ids.Contains(listed.CveId)), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, Vulnerability> { [listed.CveId] = listed });

        _repository
            .Setup(r => r.AddVulnerabilityAsync(It.IsAny<Vulnerability>(), It.IsAny<CancellationToken>()))
            .Callback<Vulnerability, CancellationToken>((v, _) => _added.Add(v))
            .Returns(Task.CompletedTask);

        // The three stages that run before the package one, answered with nothing so this test is
        // only about the fourth.
        _repository
            .Setup(r => r.GetKevCvesToScoreAsync(It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<Vulnerability>());
        _repository
            .Setup(r => r.GetKnownExploitedAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<Vulnerability>());
        _repository
            .Setup(r => r.GetMappingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<CpeMapping>());
        _repository
            .Setup(r => r.GetInstalledApplicationSubjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<DiscoveredSubject>());
        _repository
            .Setup(r => r.GetOperatingSystemFactsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<HostOperatingSystemFacts>());
        _repository
            .Setup(r => r.GetInstalledVersionsBySubjectAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, IReadOnlyList<string>>());
        _repository
            .Setup(r => r.GetAssessmentsDueAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<CpeAssessment>());

        // The package stage's own reconcile: nothing to add and nothing stale, so `due` below is
        // exactly what the test hands it.
        _packageRepository
            .Setup(p => p.GetDistinctPackageTriplesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PackageTriple>());
        _repository
            .Setup(r => r.GetQueuedPackageTriplesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PackageTriple>());
        _repository
            .Setup(r => r.GetOsvAdvisoriesAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, OsvAdvisory>(StringComparer.OrdinalIgnoreCase));

        // A UBUNTU-CVE- identifier names its own CVE, but an unscored CVE still has its record
        // fetched for a vector. No vector here, which is a real answer for a distribution-only
        // advisory and keeps this test off the scoring path.
        _osvClient
            .Setup(c => c.GetAdvisoryAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string osvId, CancellationToken _) =>
                new OsvAdvisoryRecord(new[] { OsvAdvisory.CveFromIdentifier(osvId) ?? osvId }, null));
    }

    private RunVulnerabilityAssessmentCommandHandler Handler() => new(
        _settingsProvider.Object,
        _settingsRepository.Object,
        _repository.Object,
        _kevCatalogClient.Object,
        new Mock<IVulnCheckKevClient>().Object,
        _nvdClient.Object,
        _osvClient.Object,
        _packageRepository.Object,
        _cpeSuggestionClient.Object,
        TestAiResolver.Over(_aiAgentSettingsRepository.Object),
        _unitOfWork.Object,
        _progress.Object);

    private void Packages(Func<OsvPackageQuery, OsvQueryResult> answer, params PackageAssessment[] packages)
    {
        _repository.Setup(r => r.GetPackageAssessmentsDueAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(packages);
        _osvClient.Setup(c => c.QueryBatchAsync(It.IsAny<IReadOnlyList<OsvPackageQuery>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<OsvPackageQuery> queries, CancellationToken _) => queries.Select(answer).ToList());
    }

    private void Cached(params OsvAdvisory[] records) => _repository
        .Setup(r => r.GetOsvAdvisoriesAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
        .ReturnsAsync(records.ToDictionary(a => a.OsvId, StringComparer.OrdinalIgnoreCase));

    private void AssertPreserved(PackageAssessment assessment)
    {
        Assert.NotNull(assessment.LastError);
        Assert.Equal(3, assessment.MatchCount);
        Assert.Equal(1, assessment.KnownExploitedCount);
        _repository.Verify(r => r.ReplacePackageMatchesAsync(
            assessment.Id, It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("Ubuntu:22.04", "UBUNTU-CVE-2024-2511")]
    [InlineData("Debian:12", "DEBIAN-CVE-2024-2511")]
    [InlineData("Alpine:v3.19", "ALPINE-CVE-2024-2511")]
    [InlineData("Rocky Linux:9", "CVE-2024-2511")]
    public async Task TrustedDirectIdsNeedNoRecordLookupForAScoredCve(string ecosystem, string id)
    {
        var package = PackageAssessment.Queue(ecosystem, "openssl", "1");
        Packages(q => new OsvQueryResult(q, [id]), package);
        var known = Vulnerability.Create("CVE-2024-2511");
        known.ApplyKevEntry(null, null, false, null, null);
        known.ApplyDerivedScore(7.8, "HIGH", "3.1", "CVSS:3.1/AV:L");
        _repository.Setup(r => r.GetVulnerabilitiesByCveIdAsync(
            It.Is<IReadOnlyCollection<string>>(ids => ids.Contains(known.CveId)), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, Vulnerability> { [known.CveId] = known });

        var result = await Handler().Handle(new(), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(1, package.MatchCount);
        Assert.Equal(1, package.KnownExploitedCount);
        _osvClient.Verify(c => c.GetAdvisoryAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task MissingEvidencePreservesOnlyAffectedPackagesAndOptionalScoreFailuresDoNotLoseDirectIds()
    {
        var packages = new[] { "incomplete", "malformed", "missing", "unavailable", "empty", "untrusted", "clean", "direct" }
            .Select(name => PackageAssessment.Queue("Debian:12", name, "1")).ToArray();
        foreach (var p in packages) p.RecordAssessment(3, 1);
        var previousChecks = packages.Take(6).Select(p => p.ResolutionCheckedUtc).ToArray();
        Packages(q => q.Name switch
        {
            "incomplete" => new OsvQueryResult(q, ["DEBIAN-CVE-2025-1234"], Error: "Incomplete page"),
            "malformed" => new OsvQueryResult(q, ["DEBIAN-CVE-2025-1234", ""]),
            "missing" => new OsvQueryResult(q, ["DSA-1001-1"]),
            "unavailable" => new OsvQueryResult(q, ["DSA-1002-1", "DEBIAN-CVE-2025-2222"]),
            "empty" => new OsvQueryResult(q, ["DSA-1003-1"]),
            "untrusted" => new OsvQueryResult(q, ["OTHER-CVE-2025-1234"]),
            "direct" => new OsvQueryResult(q, ["DEBIAN-CVE-2025-6789"]),
            _ => new OsvQueryResult(q, [])
        }, packages);
        _osvClient.Setup(c => c.GetAdvisoryAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("OSV unavailable"));
        _osvClient.Setup(c => c.GetAdvisoryAsync("DSA-1001-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync((OsvAdvisoryRecord)null!);
        _osvClient.Setup(c => c.GetAdvisoryAsync("DSA-1003-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OsvAdvisoryRecord([], null));

        var result = await Handler().Handle(new(), CancellationToken.None);

        Assert.Equal(6, result.AssessmentsFailed);
        Assert.Equal(2, result.AssessmentsCompleted);
        Assert.All(packages.Take(6), AssertPreserved);
        Assert.Equal(previousChecks, packages.Take(6).Select(p => p.ResolutionCheckedUtc));
        Assert.Equal(["CVE-2025-2222"], packages[3].PartialCveIds);
        Assert.Equal(packages[3].LastAssessedUtc, packages[3].PartialEvidenceUtc);
        Assert.All(packages.Where(p => p != packages[3]), p => Assert.Null(p.PartialCveIds));
        Assert.Equal(0, packages[6].MatchCount);
        Assert.Null(packages[6].LastError);
        Assert.Equal(packages[6].LastAssessedUtc, packages[6].ResolutionCheckedUtc);
        Assert.Equal(1, packages[7].MatchCount);
        Assert.Null(packages[7].LastError);
        Assert.Equal("CVE-2025-6789", Assert.Single(_added).CveId);
        _osvClient.Verify(c => c.GetAdvisoryAsync("DEBIAN-CVE-2025-2222", It.IsAny<CancellationToken>()), Times.Never);
        _repository.Verify(r => r.AddOsvAdvisoryAsync(It.IsAny<OsvAdvisory>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EmptyAndStaleCacheEntriesRefreshInPlaceAndOlderDetailsDoNotReplaceThem()
    {
        var old = OsvAdvisory.Create("DSA-1001-1", ["CVE-2024-1001"]);
        var empty = OsvAdvisory.Create("DSA-1002-1", []);
        var stale = OsvAdvisory.Create("DSA-1003-1", ["CVE-2024-1003"]);
        var current = OsvAdvisory.Create("DSA-1004-1", ["CVE-2024-1004"]);
        Cached(old, empty, stale, current);
        var revision = current.CreatedAtUtc.AddTicks(1);
        var packages = new[] { old, empty, stale, current }.Select(a => PackageAssessment.Queue("Debian:12", a.OsvId, "1")).ToArray();
        packages[2].RecordAssessment(3, 1);
        Packages(q => new OsvQueryResult(q, [q.Name], new Dictionary<string, DateTimeOffset>
        {
            [q.Name] = q.Name == current.OsvId || q.Name == empty.OsvId ? revision.AddHours(-1) : revision
        }), packages);
        _osvClient.Setup(c => c.GetAdvisoryAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) =>
                new OsvAdvisoryRecord(["CVE-2025-1234"], null, id == stale.OsvId ? revision.AddHours(-1) : revision));

        var result = await Handler().Handle(new(), CancellationToken.None);

        Assert.Equal(3, result.AssessmentsCompleted);
        Assert.Equal(1, result.AssessmentsFailed);
        AssertPreserved(packages[2]);
        Assert.Equal("CVE-2025-1234", old.CveIds);
        Assert.NotNull(old.UpdatedAtUtc);
        Assert.Equal("CVE-2025-1234", empty.CveIds);
        Assert.Equal("CVE-2024-1003", stale.CveIds);
        Assert.Null(stale.UpdatedAtUtc);
        Assert.Null(current.UpdatedAtUtc);
        Assert.False(current.CanReuse(null, current.CreatedAtUtc.AddDays(2)));
        _osvClient.Verify(c => c.GetAdvisoryAsync(current.OsvId, It.IsAny<CancellationToken>()), Times.Never);
        _repository.Verify(r => r.AddOsvAdvisoryAsync(It.IsAny<OsvAdvisory>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task MultiCveNoticesNeedIndependentEvidenceForTheSamePackageAndNeverSupplyASharedScore()
    {
        var ambiguous = PackageAssessment.Queue("Ubuntu:22.04", "first", "1");
        var corroborated = PackageAssessment.Queue("Ubuntu:22.04", "second", "1");
        ambiguous.RecordAssessment(3, 1);
        Cached(OsvAdvisory.Create("USN-1234-1", ["CVE-2025-1234", "CVE-2025-5678"],
            "CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H"));
        Packages(q => new OsvQueryResult(q, q.Name == ambiguous.Name
            ? ["USN-1234-1", "UBUNTU-CVE-2025-1234"]
            : ["USN-1234-1", "UBUNTU-CVE-2025-1234", "UBUNTU-CVE-2025-5678"]), ambiguous, corroborated);

        var result = await Handler().Handle(new(), CancellationToken.None);

        Assert.Equal(1, result.AssessmentsCompleted);
        Assert.Equal(1, result.AssessmentsFailed);
        AssertPreserved(ambiguous);
        Assert.Equal(["CVE-2025-1234"], ambiguous.PartialCveIds);
        Assert.Null(corroborated.PartialCveIds);
        Assert.Equal(2, corroborated.MatchCount);
        Assert.Null(corroborated.LastError);
        Assert.Equal(2, _added.Count);
        Assert.All(_added, v => Assert.Null(v.CvssBaseScore));
        _osvClient.Verify(c => c.GetAdvisoryAsync("USN-1234-1", It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SingleCveAdvisorySuppliesTheScoreWithoutASecondRequestForTheDirectId()
    {
        var package = PackageAssessment.Queue("Debian:12", "openssl", "1");
        Packages(q => new OsvQueryResult(q, ["DSA-1234-1", "DEBIAN-CVE-2025-1234"]), package);
        _osvClient.Setup(c => c.GetAdvisoryAsync("DSA-1234-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OsvAdvisoryRecord(["CVE-2025-1234"], "CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H"));

        var result = await Handler().Handle(new(), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(1, package.MatchCount);
        Assert.Equal(9.8, Assert.Single(_added).CvssBaseScore);
        _osvClient.Verify(c => c.GetAdvisoryAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OneBudgetAcrossBatchesCountsFailedRequestsAndLeavesRoomForOtherPackages()
    {
        var bulk = PackageAssessment.Queue("Ubuntu:22.04", "bulk", "1");
        var outage = PackageAssessment.Queue("Ubuntu:22.04", "outage", "1");
        var small = PackageAssessment.Queue("Ubuntu:22.04", "small", "1");
        var later = PackageAssessment.Queue("Debian:12", "later", "1");
        var direct = PackageAssessment.Queue("Debian:12", "direct", "1");
        bulk.RecordAssessment(3, 1);
        outage.RecordAssessment(3, 1);
        var many = Enumerable.Range(1000, 1501).Select(n => $"USN-{n}-1").ToArray();
        Packages(q => new OsvQueryResult(q, q.Name switch
        {
            "bulk" => many,
            "outage" => ["USN-9000-1"],
            "small" => ["USN-9001-1"],
            "later" => ["DSA-9002-1"],
            _ => ["DEBIAN-CVE-2025-4567"]
        }), bulk, outage, small, later, direct);
        _osvClient.Setup(c => c.GetAdvisoryAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OsvAdvisoryRecord(["CVE-2025-1234"], null));
        _osvClient.Setup(c => c.GetAdvisoryAsync("USN-9000-1", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("OSV unavailable"));

        var handler = Handler();
        var result = await handler.Handle(new(), CancellationToken.None);

        Assert.Equal(3, result.AssessmentsCompleted);
        Assert.Equal(2, result.AssessmentsFailed);
        AssertPreserved(bulk);
        Assert.Contains("budget", bulk.LastError);
        AssertPreserved(outage);
        Assert.All(new[] { small, later, direct }, package =>
        {
            Assert.Equal(1, package.MatchCount);
            Assert.Null(package.LastError);
        });
        _osvClient.Verify(c => c.GetAdvisoryAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(1500));
        _osvClient.Verify(c => c.GetAdvisoryAsync("DEBIAN-CVE-2025-4567", It.IsAny<CancellationToken>()), Times.Never);

        Packages(q => new OsvQueryResult(q, ["USN-9998-1"]), bulk);
        Assert.True((await handler.Handle(new(), CancellationToken.None)).Succeeded);
        Assert.Null(bulk.LastError);
        _osvClient.Verify(c => c.GetAdvisoryAsync("USN-9998-1", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Two_packages_in_one_batch_sharing_a_cve_create_one_vulnerability_row()
    {
        // The same source package at two installed versions — one ecosystem, so one batch, and one
        // save covering both.
        var first = PackageAssessment.Queue("Ubuntu:22.04", "openssl", "3.0.2-0ubuntu1.15");
        var second = PackageAssessment.Queue("Ubuntu:22.04", "openssl", "3.0.2-0ubuntu1.19");

        _repository
            .Setup(r => r.GetPackageAssessmentsDueAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { first, second });

        // Both affected by the same CVE. Only one optional vector lookup is needed.
        _osvClient
            .Setup(c => c.QueryBatchAsync(It.IsAny<IReadOnlyList<OsvPackageQuery>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<OsvPackageQuery> queries, CancellationToken _) => queries
                .Select(q => new OsvQueryResult(q, new[] { "UBUNTU-CVE-2024-2511" }))
                .ToList());

        await Handler().Handle(new RunVulnerabilityAssessmentCommand(), CancellationToken.None);

        // One row, not two. Two is the unique-index violation on Vulnerabilities.CveId.
        Assert.Equal(new[] { "CVE-2024-2511" }, _added.Select(v => v.CveId).ToArray());
        _osvClient.Verify(c => c.GetAdvisoryAsync("UBUNTU-CVE-2024-2511", It.IsAny<CancellationToken>()), Times.Once);

        // And both packages still get their own match rows against it — the fix must not collapse
        // two packages' findings into one.
        _repository.Verify(
            r => r.ReplacePackageMatchesAsync(first.Id, It.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 1), It.IsAny<CancellationToken>()),
            Times.Once());
        _repository.Verify(
            r => r.ReplacePackageMatchesAsync(second.Id, It.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 1), It.IsAny<CancellationToken>()),
            Times.Once());
    }

    /// <summary>
    /// A batch whose save failed must not ride along on the next batch's successful one.
    /// </summary>
    /// <remarks>
    /// Its <c>RecordAssessment</c> mutations are still tracked as Modified, and
    /// The failed batch rolled back the replacement, so no later save should commit a new count for it.
    /// </remarks>
    [Fact]
    public async Task A_failed_version_write_discards_only_that_assessment_and_counts_the_next_commit()
    {
        var mapping = CpeMapping.Discover(CpeSubjectKind.Application, "example", "Example");
        mapping.Confirm("example", "app", CpeSuggestionSource.Manual);
        var first = CpeAssessment.Queue(mapping.Id, "1");
        var second = CpeAssessment.Queue(mapping.Id, "2");
        var ct = CancellationToken.None;
        _repository.Setup(r => r.GetMappingsAsync(ct)).ReturnsAsync([mapping]);
        _repository.Setup(r => r.GetInstalledVersionsBySubjectAsync(ct))
            .ReturnsAsync(new Dictionary<string, IReadOnlyList<string>> { [mapping.SubjectKey] = ["1", "2"] });
        _repository.Setup(r => r.GetAssessmentsForMappingAsync(mapping.Id, ct)).ReturnsAsync([first, second]);
        _repository.Setup(r => r.GetAssessmentsDueAsync(It.IsAny<int>(), ct)).ReturnsAsync([first, second]);
        _repository.Setup(r => r.GetPackageAssessmentsDueAsync(It.IsAny<int>(), ct)).ReturnsAsync([]);
        _repository.Setup(r => r.GetNotAffectedCveIdsAsync(mapping.Id, It.IsAny<string>(), ct)).ReturnsAsync(new HashSet<string>());
        _nvdClient.Setup(n => n.GetCvesForCpeAsync(It.IsAny<string>(), null, ct)).ReturnsAsync([]);
        var failed = false;
        _unitOfWork.Setup(u => u.SaveChangesAsync(ct)).Returns(() =>
        {
            if (!first.ApplicabilityChecked || failed) return Task.FromResult(0);
            failed = true;
            throw new InvalidOperationException("simulated failed pair write");
        });

        var result = await Handler().Handle(new(), ct);
        _repository.Verify(r => r.DetachCpeAssessment(first), Times.Once);
        _repository.Verify(r => r.DetachCpeAssessment(second), Times.Never);
        Assert.True(second.ApplicabilityChecked);
        Assert.Equal(1, result.AssessmentsFailed);
        Assert.Equal(1, result.AssessmentsCompleted);
    }

    [Fact]
    public async Task A_partial_batch_does_not_publish_new_counts_or_replace_earlier_matches()
    {
        var first = PackageAssessment.Queue("Debian:12", "first", "1");
        first.RecordAssessment(3, 1);
        var second = PackageAssessment.Queue("Debian:12", "second", "1");
        var ct = CancellationToken.None;
        _repository.Setup(r => r.GetPackageAssessmentsDueAsync(It.IsAny<int>(), ct)).ReturnsAsync([first, second]);
        _osvClient.Setup(c => c.QueryBatchAsync(It.IsAny<IReadOnlyList<OsvPackageQuery>>(), ct))
            .ReturnsAsync((IReadOnlyList<OsvPackageQuery> queries, CancellationToken _) =>
                queries.Select(q => new OsvQueryResult(q, [])).ToList());
        var diagnostic = new string('x', 1022);
        _repository.Setup(r => r.ReplacePackageMatchesAsync(second.Id, It.IsAny<IReadOnlyCollection<Guid>>(), ct))
            .ThrowsAsync(new InvalidOperationException(diagnostic + "\U0001F6A7 simulated match error"));

        var result = await Handler().Handle(new(), ct);

        Assert.False(result.Succeeded);
        Assert.Equal(2, result.AssessmentsFailed);
        Assert.Equal(0, result.AssessmentsCompleted);
        Assert.Equal(3, first.MatchCount);
        Assert.Equal(1, first.KnownExploitedCount);
        Assert.Equal(diagnostic + "…", first.LastError);
        Assert.Equal(first.LastError, second.LastError);
        _repository.Verify(r => r.DetachAssessedVulnerabilities(), Times.AtLeastOnce);
    }

    [Fact]
    public async Task A_failed_batch_save_detaches_that_batch()
    {
        var assessment = PackageAssessment.Queue("Ubuntu:22.04", "openssl", "3.0.2-0ubuntu1.15");

        _repository
            .Setup(r => r.GetPackageAssessmentsDueAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { assessment });

        _osvClient
            .Setup(c => c.QueryBatchAsync(It.IsAny<IReadOnlyList<OsvPackageQuery>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<OsvPackageQuery> queries, CancellationToken _) => queries
                .Select(q => new OsvQueryResult(q, new[] { "UBUNTU-CVE-2024-2511" }))
                .ToList());

        // The stages before this one save too, and they must succeed — so the failure is keyed on
        // having reached the batch's own work rather than on counting saves, which would move with
        // any change to the stages above.
        var inBatch = false;
        _repository
            .Setup(r => r.ReplacePackageMatchesAsync(
                It.IsAny<Guid>(), It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .Callback(() => inBatch = true)
            .Returns(Task.CompletedTask);

        _unitOfWork
            .Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(_ => inBatch
                ? throw new InvalidOperationException(
                    "An error occurred while saving the entity changes. See the inner exception for details.",
                    new InvalidOperationException("duplicate key value violates unique constraint \"IX_vulnerabilities_CveId\""))
                : Task.FromResult(0));

        var result = await Handler().Handle(new RunVulnerabilityAssessmentCommand(), CancellationToken.None);

        _repository.Verify(
            r => r.DetachPackageAssessments(It.Is<IReadOnlyCollection<PackageAssessment>>(b => b.Contains(assessment))),
            Times.Once());
        _repository.Verify(r => r.MarkPackageSaveFailedAsync(
            It.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 1 && ids.Contains(assessment.Id)),
            It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Once());

        // And the reported problem carries what the database said, not just the wrapper's fixed
        // sentence — this string is the only account of a failed run anybody gets.
        Assert.Contains("IX_vulnerabilities_CveId", result.Message);
        Assert.False(result.Succeeded);
        Assert.Equal(0, result.AssessmentsCompleted);
        Assert.Equal(1, result.AssessmentsFailed);
    }
}
