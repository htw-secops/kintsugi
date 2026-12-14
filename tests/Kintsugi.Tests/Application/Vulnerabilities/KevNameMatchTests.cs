using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Vulnerabilities;

namespace Kintsugi.Tests.Application.Vulnerabilities;

public class KevNameMatchTests
{
    private static readonly IReadOnlyList<KevProductName> Catalogue =
    [
        new("CVE-1", "Mozilla", "Firefox"),
        new("CVE-2", "Mozilla", "Firefox ESR"),
        new("CVE-3", "Adobe", "Acrobat and Reader"),
        new("CVE-4", "Slackware", "Linux"),
        new("CVE-5", "Google", "Chromium V8"),
    ];

    [Fact]
    public void Counts_every_entry_that_shares_a_vendor_word_and_a_product_word()
    {
        Assert.Equal(2, KevNameMatch.CountFor("mozilla", "firefox", Catalogue));
    }

    [Fact]
    public void Matches_a_cpe_name_with_underscores_to_cisas_wording()
    {
        Assert.Equal(1, KevNameMatch.CountFor("adobe", "acrobat_reader_dc", Catalogue));
    }

    [Fact]
    public void Matches_whole_words_only_so_slack_is_not_slackware()
    {
        Assert.Equal(0, KevNameMatch.CountFor("slack", "slack", Catalogue));
    }

    [Fact]
    public void A_product_nobody_has_exploited_counts_zero()
    {
        Assert.Equal(0, KevNameMatch.CountFor("notion", "notion_calendar", Catalogue));
    }

    [Fact]
    public void Is_unknown_without_names_to_compare_or_without_a_mapping()
    {
        Assert.Null(KevNameMatch.CountFor("mozilla", "firefox", []));
        Assert.Null(KevNameMatch.CountFor(null, "firefox", Catalogue));
        Assert.Null(KevNameMatch.CountFor("mozilla", " ", Catalogue));
    }

    [Fact]
    public void Counts_a_cve_once_however_many_rows_name_it()
    {
        IReadOnlyList<KevProductName> twice = [new("CVE-9", "Mozilla", "Firefox"), new("cve-9", "Mozilla", "Firefox")];
        Assert.Equal(1, KevNameMatch.CountFor("mozilla", "firefox", twice));
    }
}
