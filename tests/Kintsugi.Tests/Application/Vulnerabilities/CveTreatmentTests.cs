using Moq;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Vulnerabilities.Commands.ClearCveTreatment;
using Kintsugi.Application.Vulnerabilities.Commands.SetCveTreatment;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Tests.Application.Vulnerabilities;

public class CveTreatmentTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Record_TrimsAndUpperCases_AndAControlIsOptional()
    {
        var t = CveTreatment.Record(" cve-2026-1234 ", "  Platform team ", new DateOnly(2026, 12, 31), "   ", "sara", Now);

        Assert.Equal("CVE-2026-1234", t.CveId);
        Assert.Equal("Platform team", t.Owner);
        Assert.Null(t.InterimControl);
        Assert.Equal(Now, t.UpdatedUtc);
    }

    [Theory]
    [InlineData("not-a-cve", "owner", "sara")]
    [InlineData("CVE-2026-1234", "   ", "sara")]
    [InlineData("CVE-2026-1234", "owner", " ")]
    public void Record_RefusesABadIdAnEmptyOwnerAndNoName(string cve, string owner, string by) =>
        Assert.Throws<DomainException>(() => CveTreatment.Record(cve, owner, null, null, by, Now));

    [Fact]
    public void Record_RefusesTooLongText()
    {
        Assert.Throws<DomainException>(() => CveTreatment.Record("CVE-2026-1001", new string('x', CveTreatment.MaxOwnerLength + 1), null, null, "sara", Now));
        Assert.Throws<DomainException>(() => CveTreatment.Record("CVE-2026-1001", "o", null, new string('x', CveTreatment.MaxInterimControlLength + 1), "sara", Now));
    }

    private static (SetCveTreatmentCommandHandler Handler, Mock<ICveTreatmentRepository> Treatments, Mock<IUnitOfWork> Uow) Set(bool cveKnown, CveTreatment? existing)
    {
        var treatments = new Mock<ICveTreatmentRepository>();
        treatments.Setup(t => t.GetAsync("CVE-2026-1001", It.IsAny<CancellationToken>())).ReturnsAsync(existing);
        var vulnerabilities = new Mock<IVulnerabilityRepository>();
        vulnerabilities
            .Setup(v => v.GetVulnerabilitiesByCveIdAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(cveKnown
                ? new Dictionary<string, Vulnerability> { ["CVE-2026-1001"] = Vulnerability.Create("CVE-2026-1001") }
                : new Dictionary<string, Vulnerability>());
        var uow = new Mock<IUnitOfWork>();
        return (new SetCveTreatmentCommandHandler(treatments.Object, vulnerabilities.Object, uow.Object), treatments, uow);
    }

    [Fact]
    public async Task Set_AddsARecordForAKnownCve()
    {
        var (handler, treatments, uow) = Set(cveKnown: true, existing: null);

        await handler.Handle(new SetCveTreatmentCommand("cve-2026-1001", "Platform", new DateOnly(2026, 12, 31), "Proxy rule", "sara"), default);

        treatments.Verify(t => t.AddAsync(It.Is<CveTreatment>(x => x.CveId == "CVE-2026-1001" && x.Owner == "Platform" && x.UpdatedBy == "sara"), It.IsAny<CancellationToken>()), Times.Once);
        uow.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Set_ReplacesAnExistingRecordInsteadOfAddingASecond()
    {
        var existing = CveTreatment.Record("CVE-2026-1001", "Old owner", null, "Old control", "tom", Now.AddDays(-3));
        var (handler, treatments, _) = Set(cveKnown: true, existing);

        await handler.Handle(new SetCveTreatmentCommand("CVE-2026-1001", "New owner", null, null, "sara"), default);

        Assert.Equal("New owner", existing.Owner);
        Assert.Null(existing.InterimControl);   // an empty control replaces the old one: the form shows what is stored
        Assert.Equal("sara", existing.UpdatedBy);
        treatments.Verify(t => t.AddAsync(It.IsAny<CveTreatment>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Set_RefusesACveKintsugiHoldsNoRecordOf()
    {
        var (handler, treatments, uow) = Set(cveKnown: false, existing: null);

        await Assert.ThrowsAsync<NotFoundException>(() => handler.Handle(new SetCveTreatmentCommand("CVE-2026-1001", "Platform", null, null, "sara"), default));

        treatments.Verify(t => t.AddAsync(It.IsAny<CveTreatment>(), It.IsAny<CancellationToken>()), Times.Never);
        uow.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Clear_RemovesTheRecord_AndAnswers404WhenThereIsNone()
    {
        var existing = CveTreatment.Record("CVE-2026-1001", "Platform", null, null, "sara", Now);
        var treatments = new Mock<ICveTreatmentRepository>();
        treatments.Setup(t => t.GetAsync("CVE-2026-1001", It.IsAny<CancellationToken>())).ReturnsAsync(existing);
        treatments.Setup(t => t.GetAsync("CVE-2026-1002", It.IsAny<CancellationToken>())).ReturnsAsync((CveTreatment?)null);
        var handler = new ClearCveTreatmentCommandHandler(treatments.Object, new Mock<IUnitOfWork>().Object);

        await handler.Handle(new ClearCveTreatmentCommand("cve-2026-1001"), default);

        treatments.Verify(t => t.Remove(existing), Times.Once);
        await Assert.ThrowsAsync<NotFoundException>(() => handler.Handle(new ClearCveTreatmentCommand("CVE-2026-1002"), default));
    }
}
