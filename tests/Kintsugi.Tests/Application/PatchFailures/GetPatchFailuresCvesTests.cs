using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.PatchFailures;
using Kintsugi.Application.PatchFailures.Queries.GetPatchFailures;
using Kintsugi.Domain.Enums;
using Moq;

namespace Kintsugi.Tests.Application.PatchFailures;

/// <summary>Repair Drafts names the exploited CVEs a signature lets Kintsugi patch.</summary>
public class GetPatchFailuresCvesTests
{
    private readonly Mock<IPatchFailureRepository> _failures = new();
    private readonly Mock<IVulnerabilityRepository> _vulnerabilities = new();

    private static PatchFailureDto Row(string application, DateTimeOffset? drafted) => new(
        Guid.NewGuid(), Guid.NewGuid(), "host", null, application, "Windows", null, null, "failed",
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 2, PatchFailureResolution.Outstanding, null, true, true,
        UpgradeMethod.Unknown, RepairDraftedUtc: drafted);

    private async Task<IReadOnlyList<PatchFailureDto>> Run(params PatchFailureDto[] rows)
    {
        _failures.Setup(f => f.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(rows);
        _vulnerabilities.Setup(v => v.GetKnownExploitedApplicationCveMatchesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ApplicationCveMatch("DBeaver", "1.0", "CVE-2026-0002"), new ApplicationCveMatch("dbeaver", "2.0", "CVE-2026-0001")]);
        _vulnerabilities.Setup(v => v.GetVulnCheckListedApplicationCveMatchesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ApplicationCveMatch("dbeaver", "1.0", "CVE-2026-0002"), new ApplicationCveMatch("other", "1.0", "CVE-2026-0009")]);
        return await new GetPatchFailuresQueryHandler(_failures.Object, _vulnerabilities.Object)
            .Handle(new GetPatchFailuresQuery(), CancellationToken.None);
    }

    [Fact]
    public async Task ARowWithADraftListsItsExploitedCvesOnceEach()
    {
        var result = await Run(Row("DBeaver", DateTimeOffset.UtcNow));

        Assert.Equal(["CVE-2026-0001", "CVE-2026-0002"], result.Single().ExploitedCves);
    }

    [Fact]
    public async Task ARowWithoutADraftListsNone()
    {
        var result = await Run(Row("DBeaver", null));

        Assert.Null(result.Single().ExploitedCves);
    }

    [Fact]
    public async Task NoDraftAnywhereSkipsTheVulnerabilityReads()
    {
        await Run(Row("DBeaver", null));

        _vulnerabilities.Verify(v => v.GetKnownExploitedApplicationCveMatchesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }
}
