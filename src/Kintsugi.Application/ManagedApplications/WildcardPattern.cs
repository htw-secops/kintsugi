namespace Kintsugi.Application.ManagedApplications;

/// <summary>
/// A managed-application name pattern where <c>*</c> stands for any run of characters and everything else is
/// literal, compared ignoring case. Used by <see cref="ManagedOwnerLookup"/> and <see cref="ManagedApplicationMatcher"/>.
/// </summary>
/// <remarks>
/// Deliberately not a <c>Regex</c>: a regex needs a match timeout to be safe, and a wall-clock timeout trips when the
/// API container is CPU-throttled and a thread is frozen mid-match, failing the whole request (IP-1202/IP-1203). This
/// has no timeout to trip and is linear in the name. Case uses <see cref="StringComparison.OrdinalIgnoreCase"/> to
/// agree with <c>ManagedOwnerLookup._exact</c>. A <c>*</c> also matches a newline (the old regex's <c>.</c> did not);
/// application names never contain one.
/// </remarks>
public sealed class WildcardPattern
{
    private readonly string _pattern;
    private readonly string[] _parts;

    public WildcardPattern(string pattern)
    {
        _pattern = pattern;
        _parts = pattern.Split('*');
    }

    public bool IsMatch(string name)
    {
        if (_parts.Length == 1)
        {
            return string.Equals(name, _pattern, StringComparison.OrdinalIgnoreCase);
        }

        var first = _parts[0];
        var last = _parts[^1];
        if (name.Length < first.Length + last.Length
            || !name.StartsWith(first, StringComparison.OrdinalIgnoreCase)
            || !name.EndsWith(last, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var pos = first.Length;
        var end = name.Length - last.Length;
        for (var i = 1; i < _parts.Length - 1; i++)
        {
            var part = _parts[i];
            if (part.Length == 0)
            {
                continue;
            }

            var idx = name.IndexOf(part, pos, end - pos, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return false;
            }

            pos = idx + part.Length;
        }

        return true;
    }
}
