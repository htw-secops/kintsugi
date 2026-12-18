using System.Globalization;

namespace Kintsugi.Infrastructure.Vulnerabilities;

/// <summary>
/// Debian Policy §5.6.12, for Ubuntu OSV ECOSYSTEM ranges. In particular an epoch
/// outranks the upstream version, "~" sorts before end of string, and the Debian
/// revision is compared separately. That last part carries Ubuntu's backports.
/// </summary>
internal readonly record struct OsvDebianVersion(int Epoch, string Upstream, string Revision)
    : IComparable<OsvDebianVersion>
{
    public static bool TryParse(string? value, out OsvDebianVersion version)
    {
        version = default;
        if (string.IsNullOrEmpty(value)) return false;
        var epoch = 0;
        var colon = value.IndexOf(':');
        if (colon >= 0)
        {
            if (!value[..colon].All(char.IsAsciiDigit)
                || !int.TryParse(value.AsSpan(0, colon), NumberStyles.None, CultureInfo.InvariantCulture, out epoch))
                return false;
            value = value[(colon + 1)..];
        }

        var dash = value.LastIndexOf('-');
        var upstream = dash < 0 ? value : value[..dash];
        var revision = dash < 0 ? "0" : value[(dash + 1)..];
        if (upstream.Length == 0 || !char.IsAsciiDigit(upstream[0]) || revision.Length == 0
            || !upstream.All(c => IsVersionChar(c) || c is '-' or ':') || !revision.All(IsVersionChar))
            return false;

        version = new OsvDebianVersion(epoch, upstream, revision);
        return true;

        static bool IsVersionChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '.' or '+' or '~';
    }

    public int CompareTo(OsvDebianVersion other)
    {
        var result = Epoch.CompareTo(other.Epoch);
        if (result == 0) result = ComparePart(Upstream, other.Upstream);
        return result != 0 ? result : ComparePart(Revision, other.Revision);
    }

    private static int ComparePart(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
    {
        while (!left.IsEmpty || !right.IsEmpty)
        {
            while (NonDigit(left) || NonDigit(right))
            {
                var diff = Order(left) - Order(right);
                if (diff != 0) return diff;
                left = left[1..];
                right = right[1..];
            }

            // Arbitrarily long digit runs compare numerically without parsing into a machine integer.
            left = left.TrimStart('0');
            right = right.TrimStart('0');
            var a = DigitCount(left);
            var b = DigitCount(right);
            if (a != b) return a.CompareTo(b);
            var digits = left[..a].SequenceCompareTo(right[..b]);
            if (digits != 0) return digits;
            left = left[a..];
            right = right[b..];
        }
        return 0;

        static bool NonDigit(ReadOnlySpan<char> part) => !part.IsEmpty && !char.IsAsciiDigit(part[0]);
        static int Order(ReadOnlySpan<char> part) => !NonDigit(part) ? 0
            : part[0] == '~' ? -1 : char.IsAsciiLetter(part[0]) ? part[0] : part[0] + 256;
        static int DigitCount(ReadOnlySpan<char> part)
        {
            var length = 0;
            while (length < part.Length && char.IsAsciiDigit(part[length])) length++;
            return length;
        }
    }
}
