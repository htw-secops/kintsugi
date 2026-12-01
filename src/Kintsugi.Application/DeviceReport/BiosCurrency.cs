using System.Text.RegularExpressions;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.DeviceReport;

/// <param name="Verdict">"Current", "Behind" or "Unknown".</param>
public record BiosCheckDto(string Verdict, string? Installed, string? Latest, DateOnly? LatestReleased, string? Source);

/// <summary>
/// Whether the BIOS a device reports is the newest its maker publishes. The two strings are never in the same form: HP
/// reports <c>X72 Ver. 01.05.04</c> against a catalog's <c>01.05.04</c>, Lenovo <c>N3QET53W (1.53 )</c> against
/// <c>1.53</c>, Dell <c>2.1.1</c> against <c>2.1.1</c>. So the catalog's version is looked for inside the reported one,
/// and failing that the dotted numbers in the reported one are compared with it, number by number.
/// </summary>
public static class BiosCurrency
{
    private static readonly Regex DottedNumber = new(@"\d+(?:\.\d+)+", RegexOptions.Compiled);

    public static BiosCheckDto Judge(string? installed, FirmwareRelease? latest)
    {
        if (string.IsNullOrWhiteSpace(installed) || latest is null)
        {
            return new BiosCheckDto("Unknown", installed, latest?.Version, latest?.Released, latest?.Source);
        }

        var verdict = Contains(installed, latest.Version) ? "Current" : Compare(installed, latest.Version);
        return new BiosCheckDto(verdict, installed, latest.Version, latest.Released, latest.Source);
    }

    /// <summary>The catalog's version as a whole token of the reported one: <c>1.53</c> is in <c>(1.53 )</c> but not in <c>1.530</c>.</summary>
    private static bool Contains(string installed, string version) =>
        Regex.IsMatch(installed, $@"(?<![\d.]){Regex.Escape(version.Trim())}(?![\d.])", RegexOptions.IgnoreCase);

    private static string Compare(string installed, string version)
    {
        var target = Parts(version);
        if (target is null)
        {
            return "Unknown";
        }

        // Only a dotted number with as many parts as the catalog's is the same kind of version; anything else (a build
        // number, a date) is not compared.
        foreach (Match match in DottedNumber.Matches(installed))
        {
            if (Parts(match.Value) is { } parts && parts.Length == target.Length)
            {
                return parts.SequenceEqual(target) ? "Current" : Less(parts, target) ? "Behind" : "Current";
            }
        }

        return "Unknown";
    }

    private static int[]? Parts(string version)
    {
        var match = DottedNumber.Match(version);
        if (!match.Success)
        {
            return null;
        }

        var parts = match.Value.Split('.');
        var numbers = new int[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], out numbers[i]))
            {
                return null;
            }
        }

        return numbers;
    }

    private static bool Less(int[] a, int[] b)
    {
        for (var i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i])
            {
                return a[i] < b[i];
            }
        }

        return false;
    }
}
