using System.Text.RegularExpressions;
using Kintsugi.Application.ManagedApplications;

namespace Kintsugi.Tests.Application.ManagedApplications;

public class WildcardPatternTests
{
    // The old ManagedOwnerLookup.ToRegex semantics, without the timeout, as the oracle.
    private static bool Oracle(string pattern, string name) =>
        new Regex("^" + string.Join(".*", pattern.Split('*').Select(Regex.Escape)) + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).IsMatch(name);

    [Theory]
    [InlineData("Microsoft.VCLibs.*", "Microsoft.VCLibs.140.00")]
    [InlineData("Microsoft.VCLibs.*", "microsoft.vclibs.")]
    [InlineData("Microsoft.VCLibs.*", "Microsoft.VCLibs")]
    [InlineData("Microsoft.VCLibs.*", "Contoso.Microsoft.VCLibs.1")]
    [InlineData("CrowdStrike*", "CrowdStrike Falcon")]
    [InlineData("CrowdStrike*", "crowdstrike")]
    [InlineData("CrowdStrike*", "Not CrowdStrike")]
    [InlineData("*Teams*", "Microsoft Teams classic")]
    [InlineData("*Teams*", "Teams")]
    [InlineData("*Teams*", "Team")]
    [InlineData("a*b*c", "abc")]
    [InlineData("a*b*c", "aXbYc")]
    [InlineData("a*b*c", "acb")]
    [InlineData("a*b*c", "abbc")]
    [InlineData("*", "anything")]
    [InlineData("*", "")]
    [InlineData("**", "anything")]
    [InlineData("**", "")]
    [InlineData("a**b", "ab")]
    [InlineData("a**b", "aXb")]
    [InlineData("a**b", "a")]
    [InlineData("ab*ba", "aba")]
    [InlineData("ab*ba", "abba")]
    [InlineData("ab*ba", "abXba")]
    [InlineData("C++ Redist*", "C++ Redist 2015")]
    [InlineData("C++ Redist*", "CCC Redist 2015")]
    [InlineData("Foo (x86)*", "Foo (x86) runtime")]
    [InlineData("Foo (x86)*", "Foo x86 runtime")]
    [InlineData("Foo.Bar", "Foo.Bar")]
    [InlineData("Foo.Bar", "FooXBar")]
    [InlineData("Foo.Bar", "foo.bar")]
    [InlineData("Foo*", "")]
    [InlineData("", "")]
    [InlineData("", "x")]
    [InlineData("a*b*c", "ABC")]
    public void MatchesTheOldRegexSemantics(string pattern, string name)
    {
        Assert.Equal(Oracle(pattern, name), new WildcardPattern(pattern).IsMatch(name));
    }

    [Fact]
    public void OverlappingPrefixAndSuffixDoNotMatch()
    {
        Assert.False(new WildcardPattern("ab*ba").IsMatch("aba"));
    }

    [Fact]
    public void ManyStarsAgainstALongNameReturnWithoutThrowing()
    {
        var pattern = new WildcardPattern("*a*a*a*a*a*a*a*a*a*a*a*a*b");

        Assert.False(pattern.IsMatch(new string('a', 10_000)));
    }
}
