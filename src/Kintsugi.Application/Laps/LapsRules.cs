using System.Text.RegularExpressions;

namespace Kintsugi.Application.Laps;

/// <summary>Boundary rules for what an agent reports. A value from an agent is a token or a name, never free text.</summary>
public static class LapsRules
{
    public const int MinReasonLength = 5;
    public const int MaxReasonLength = 500;

    private static readonly Regex Token = new(@"^[a-z0-9][a-z0-9:_.\-]{0,79}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>A state, proof or console-path token: lower-case, short, no spaces (<c>ok</c>, <c>conflict:rid-500</c>, <c>n/a</c> is written <c>n-a</c>).</summary>
    public static bool IsToken(string? value) => value is not null && Token.IsMatch(value);

    /// <summary>A name an agent lists (a local admin, a legacy account). Windows allows more than the managed-name rule does, so this is
    /// only a bound on shape: printable, short, no control characters.</summary>
    public static bool IsListedName(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 64 && value.All(c => !char.IsControl(c));

    /// <summary>Whether <paramref name="value"/> is the reveal route's generation token.</summary>
    public static bool TryParseGeneration(string? value, out string kind, out Guid pendingId)
    {
        kind = string.Empty;
        pendingId = Guid.Empty;
        if (value is "current" or "previous")
        {
            kind = value;
            return true;
        }

        if (value is not null && value.StartsWith("pending:", StringComparison.Ordinal) && Guid.TryParse(value["pending:".Length..], out pendingId))
        {
            kind = "pending";
            return true;
        }

        return false;
    }
}
