using System.Text.RegularExpressions;

namespace Kintsugi.Application.Vulnerabilities;

/// <summary>
/// Known-exploited CVEs whose NVD configuration contradicts the vendor's own bulletin, so that
/// following NVD literally can never match an affected installation. Each entry names its bulletin
/// and decides only the versions the bulletin covers unambiguously; anything else gets no decision.
/// A positive here never supplies a patch target or a mapping.
/// </summary>
public static partial class KevVendorBulletins
{
    /// <summary>CVE-2019-11634, Citrix bulletin CTX251986: Receiver for Windows before LTSR 4.9 CU6
    /// (4.9.6001). NVD lists only <c>receiver:4.9:cumulative_update_6</c>, the fixed build itself.
    /// Receiver 4.x writes <c>14.x</c> as its uninstall version ("Citrix Receiver 4.8" is 14.8.0.1010).
    /// Every 4.x release line before 4.9 is affected. 4.9 depends on the cumulative update, whose
    /// uninstall version is not given, and 4.10 to 4.12 are later numbers but earlier releases than
    /// 4.9 CU6, so those are undecided (null), never "not affected": NVD's literal <c>false</c> for
    /// them must not close a finding made on an earlier line.</summary>
    public const string CitrixReceiverCve = "CVE-2019-11634";

    [GeneratedRegex(@"\Acitrix receiver(?: [0-9]{1,2}(?:\.[0-9]{1,4}){0,3})?\z", RegexOptions.CultureInvariant)]
    private static partial Regex CitrixReceiverTitle();

    [GeneratedRegex(@"\A14\.([0-9]{1,2})\.[0-9]{1,6}(?:\.[0-9]{1,6})?\z", RegexOptions.CultureInvariant)]
    private static partial Regex CitrixReceiverVersion();

    /// <summary>True when <paramref name="subject"/> is a Citrix Receiver for Windows installation this
    /// table can judge. <paramref name="subject"/> is the normalised (lower-case) title.</summary>
    public static bool IsCitrixReceiver(string subject, string? publisher) =>
        CitrixReceiverTitle().IsMatch(subject) &&
        (publisher == null || publisher.Trim().StartsWith("Citrix", StringComparison.OrdinalIgnoreCase));

    /// <summary>For a recognised Receiver the bulletin always answers, replacing NVD's rule: affected
    /// before 4.9, otherwise undecided. An unreadable version is undecided too.</summary>
    public static IReadOnlyDictionary<string, bool?> Evaluate(string subject, string version, string? publisher)
    {
        if (!IsCitrixReceiver(subject, publisher)) return new Dictionary<string, bool?>();
        bool? affected = CitrixReceiverVersion().Match(version.Trim()) is { Success: true } match &&
            int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) < 9 ? true : null;
        return new Dictionary<string, bool?> { [CitrixReceiverCve] = affected };
    }
}
