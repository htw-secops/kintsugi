using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.Vulnerabilities;

/// <summary>
/// "How many CISA-listed exploited CVEs are filed under this vendor and product", worked out from CISA's own names.
/// </summary>
/// <remarks>
/// <para>
/// An awaiting CPE mapping has not been assessed, so what it would add to the exploited count is unknown until a
/// person confirms it. CISA's catalogue names a vendor and a product for every entry, and that is enough for a hint
/// before the decision: a mapping to a product CISA has never listed shows 0, one to a widely exploited product
/// shows how many.
/// </para>
/// <para>
/// It is deliberately approximate. CISA writes free text ("Adobe", "Acrobat and Reader") where NVD uses CPE names
/// (<c>adobe:acrobat_reader_dc</c>), so the two sides match when they share a <b>whole word</b> in the vendor and a
/// whole word in the product. Whole words, not substrings, for the reason <c>CpeConfidence</c> gives: "slack" sits
/// inside "slackware". It counts every version of the product, so a fleet already on a fixed version is still
/// counted: read it as "CISA has listed this product", never as "this many devices are exposed".
/// </para>
/// </remarks>
public static class KevNameMatch
{
    // Words that say nothing about which product it is.
    private static readonly HashSet<string> Filler = new(StringComparer.Ordinal) { "and", "the", "for", "of", "a", "an", "in", "inc", "corp", "corporation", "ltd", "llc" };

    /// <summary>
    /// The number of distinct exploited CVEs whose CISA vendor and product both share a word with
    /// <paramref name="vendor"/> and <paramref name="product"/>. Null when there is nothing to compare: the mapping
    /// has no vendor and product yet, or CISA's names have not been stored (no refresh since they were added).
    /// </summary>
    public static int? CountFor(string? vendor, string? product, IReadOnlyList<KevProductName> catalogue)
    {
        if (catalogue.Count == 0)
        {
            return null;
        }

        var vendorWords = Words(vendor);
        var productWords = Words(product);
        if (vendorWords.Count == 0 || productWords.Count == 0)
        {
            return null;
        }

        return catalogue
            .Where(k => Words(k.Vendor).Overlaps(vendorWords) && Words(k.Product).Overlaps(productWords))
            .Select(k => k.CveId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
    }

    private static HashSet<string> Words(string? text)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(text))
        {
            return words;
        }

        var current = new System.Text.StringBuilder();
        void Flush()
        {
            if (current.Length >= 2 && !Filler.Contains(current.ToString()))
            {
                words.Add(current.ToString());
            }

            current.Clear();
        }

        foreach (var c in text)
        {
            if (char.IsLetterOrDigit(c))
            {
                current.Append(char.ToLowerInvariant(c));
            }
            else
            {
                Flush();
            }
        }

        Flush();
        return words;
    }
}
