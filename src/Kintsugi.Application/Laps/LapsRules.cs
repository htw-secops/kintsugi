using System.Text.RegularExpressions;

namespace Kintsugi.Application.Laps;

/// <summary>Boundary rules for what an agent reports. A value from an agent is a token or a name, never free text.</summary>
public static class LapsRules
{
    public const int MinReasonLength = 5;
    public const int MaxReasonLength = 500;

    /// <summary>The lookup's bounds, as BitLocker's: shorter finds too much, and it is a lookup, not an export.</summary>
    public const int MinSearchLength = 3;

    public const int MaxSearchLength = 128;
    public const int MaxSearchResults = 50;

    private static readonly Regex Token = new(@"^[a-z0-9][a-z0-9:_.\-]{0,79}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>A state, proof or console-path token: lower-case, short, no spaces (<c>ok</c>, <c>conflict:rid-500</c>, <c>n/a</c> is written <c>n-a</c>).</summary>
    public static bool IsToken(string? value) => value is not null && Token.IsMatch(value);

    /// <summary>A name an agent lists (a local admin, a legacy account). Windows allows more than the managed-name rule does, so this is
    /// only a bound on shape: printable, short, no control characters.</summary>
    public static bool IsListedName(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 64 && value.All(c => !char.IsControl(c));
}
