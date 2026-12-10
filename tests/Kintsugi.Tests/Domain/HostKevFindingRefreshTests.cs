using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Domain;

public class HostKevFindingRefreshTests
{
    [Fact]
    public void AReSync_UpdatesTheRatingOnAnExistingFinding()
    {
        var now = new DateTimeOffset(2026, 12, 9, 0, 0, 0, TimeSpan.Zero);
        var finding = HostKevFinding.Create("crowdstrike_falcon", "f1", now);
        finding.Refresh(null, KevFindingState.Open, "CVE-2099-0001", null, null, "d1", "name", now, exprtRating: "high");
        Assert.Equal("HIGH", finding.ExprtRating);

        finding.Refresh(null, KevFindingState.Open, "CVE-2099-0001", null, null, "d1", "name", now.AddHours(1), exprtRating: "critical");

        Assert.Equal("CRITICAL", finding.ExprtRating);
    }
}
