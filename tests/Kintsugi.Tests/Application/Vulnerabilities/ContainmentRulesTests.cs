using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Application.Vulnerabilities;

public class ContainmentRulesTests
{
    private static Vulnerability Cve(string? vector = null, bool kev = false)
    {
        var v = Vulnerability.Create("CVE-2026-0001");
        v.ApplyNvdRecord("d", 9.8, vector, "CRITICAL", "3.1", null, null);
        if (kev)
        {
            v.ApplyKevEntry(DateTimeOffset.UtcNow, new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero), false, null, "Apply updates per vendor instructions.");
        }

        return v;
    }

    private static IReadOnlyList<SubjectRemediationDto> Subject(RemediationStatus status, int hosts = 3, string name = "7-Zip",
        VulnerabilitySubjectKind kind = VulnerabilitySubjectKind.Application, string? owner = null) =>
        [new SubjectRemediationDto(kind, name, "23.01", [new RemediationCountDto(status, hosts, owner)])];

    [Fact]
    public void NothingNeedingContainment_GivesNoSteps()
    {
        Assert.Empty(ContainmentRules.Steps(Cve("CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H", kev: true), Subject(RemediationStatus.PatchingOnSchedule)));
        Assert.Empty(ContainmentRules.Steps(Cve(), []));
    }

    [Fact]
    public void KevCisaActionIsFirst_AndKevCompromiseAdviceIsLast()
    {
        var steps = ContainmentRules.Steps(Cve("CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H", kev: true), Subject(RemediationStatus.NoUpgradePath));

        Assert.Equal(ContainmentBasis.Cisa, steps[0].Basis);
        Assert.Equal("CISA's required action: Apply updates per vendor instructions.", steps[0].Text);
        Assert.Contains("25 December 2026", steps[1].Text);
        Assert.Equal(ContainmentBasis.Kintsugi, steps[^1].Basis);
        Assert.Contains("Falcon console", steps[^1].Text);
    }

    [Fact]
    public void ANonKevCve_HasNoCisaStepsAndNoCompromiseAdvice()
    {
        var steps = ContainmentRules.Steps(Cve(), Subject(RemediationStatus.NoUpgradePath));

        Assert.DoesNotContain(steps, s => s.Basis == ContainmentBasis.Cisa);
        Assert.DoesNotContain(steps, s => s.Text.Contains("Falcon"));
    }

    [Theory]
    [InlineData("CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H", "over the network with no action")]
    [InlineData("AV:N/AC:L/Au:N/C:P/I:P/A:P", "over the network with no action")]             // v2: no UI token at all
    [InlineData("CVSS:4.0/AV:N/AC:L/AT:N/PR:N/UI:N/VC:H/VI:H/VA:H/SC:N/SI:N/SA:N", "over the network with no action")]
    [InlineData("CVSS:3.1/AV:N/AC:L/PR:N/UI:R/S:U/C:H/I:H/A:H", "open a file, link or page")]
    [InlineData("CVSS:3.1/AV:A/AC:L/PR:N/UI:R/S:U/C:H/I:H/A:H", "open a file, link or page")]
    [InlineData("CVSS:4.0/AV:N/AC:L/AT:N/PR:N/UI:A/VC:H/VI:H/VA:H/SC:N/SI:N/SA:N", "open a file, link or page")]
    [InlineData("CVSS:3.1/AV:L/AC:L/PR:L/UI:N/S:U/C:H/I:H/A:H", "needs access to the machine first")]
    [InlineData("CVSS:3.1/AV:P/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H", "needs access to the machine first")]
    public void TheVectorPicksOneStep(string vector, string expected)
    {
        var steps = ContainmentRules.Steps(Cve(vector), Subject(RemediationStatus.NoUpgradePath));

        var step = Assert.Single(steps, s => s.Basis == ContainmentBasis.CvssVector);
        Assert.Contains(expected, step.Text);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a vector")]
    public void ANullOrUnparseableVector_GivesNoVectorStep(string? vector)
    {
        var steps = ContainmentRules.Steps(Cve(vector), Subject(RemediationStatus.NoUpgradePath));

        Assert.DoesNotContain(steps, s => s.Basis == ContainmentBasis.CvssVector);
        Assert.NotEmpty(steps);
    }

    [Theory]
    [InlineData(RemediationStatus.NoFixYet, "No fixed version of 7-Zip is out yet")]
    [InlineData(RemediationStatus.NoUpgradePath, "Kintsugi can't update 7-Zip. Update it by hand on 3 hosts")]
    [InlineData(RemediationStatus.NotResearched, "hasn't researched an update for 7-Zip")]
    [InlineData(RemediationStatus.WaitingForSignature, "waiting for a signature")]
    [InlineData(RemediationStatus.ScriptFailing, "failing on 3 hosts")]
    [InlineData(RemediationStatus.PerUserInstall, "installed for one user only on 3 hosts")]
    [InlineData(RemediationStatus.ServerWindow, "Windows Server isn't updated unattended")]
    [InlineData(RemediationStatus.InMaintenance, "3 hosts are in maintenance mode")]
    [InlineData(RemediationStatus.DiskFull, "3 hosts don't have room")]
    [InlineData(RemediationStatus.ReviewFix, "Verify the vendor fix")]
    public void EachNonPatchableStatus_HasItsStep(RemediationStatus status, string expected)
    {
        var steps = ContainmentRules.Steps(Cve(), Subject(status));

        Assert.Contains(steps, s => s.Basis == ContainmentBasis.Kintsugi && s.Text.Contains(expected));
    }

    [Fact]
    public void ManagedElsewhere_NamesTheOwnerOrSaysAnotherTool()
    {
        Assert.Contains("Desktop team patches 7-Zip, not Kintsugi. Send them CVE-2026-0001 and the host count (3).",
            ContainmentRules.Steps(Cve(), Subject(RemediationStatus.ManagedElsewhere, owner: "Desktop team")).Select(s => s.Text));
        Assert.Contains(ContainmentRules.Steps(Cve(), Subject(RemediationStatus.ManagedElsewhere)), s => s.Text.StartsWith("Another tool patches 7-Zip"));
    }

    [Fact]
    public void NoFixYet_ForAnOs_SaysCheckPatchHealth()
    {
        var steps = ContainmentRules.Steps(Cve(), Subject(RemediationStatus.NoFixYet, 4, "macOS", VulnerabilitySubjectKind.OperatingSystem));

        Assert.Contains(steps, s => s.Text == "No operating system update is waiting on 4 hosts. Check Patch Health for those hosts.");
    }

    [Fact]
    public void HostCountsAreSummedAcrossSubjects_AndEachStepAppearsOnce()
    {
        var subjects = new List<SubjectRemediationDto>(Subject(RemediationStatus.InMaintenance, 2, "A"));
        subjects.AddRange(Subject(RemediationStatus.InMaintenance, 3, "B"));

        var steps = ContainmentRules.Steps(Cve(), subjects);

        Assert.Single(steps, s => s.Text.Contains("hosts are in maintenance mode"));
        Assert.Contains(steps, s => s.Text.StartsWith("5 hosts are in maintenance mode"));
    }
}
