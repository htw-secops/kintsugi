using System.Text.RegularExpressions;

namespace Kintsugi.Application.UpgradePaths;

/// <summary>
/// Finds two shapes of Windows script that fail on every PC under <c>Set-StrictMode -Version Latest</c>, which every
/// AI-written Windows script starts with: reading <c>$x.PSObject.Properties</c> where <c>$x</c> is never checked for
/// <c>$null</c>, and reading <c>HKCU:</c>, which as SYSTEM is SYSTEM's own hive. Run on every AI draft by
/// <c>AiUpgradePathResearchClient</c>, whose repair pass gets the findings.
/// </summary>
/// <remarks>
/// <para>
/// Both come from approved scripts that failed on the fleet every run (IP-1169, 2026-12-11). Get-ItemProperty returns
/// nothing for a registry key with no values, and every Windows has some under the Uninstall key (AddressBook,
/// IE40, ...), so a <c>Get-RegValue</c> helper doing <c>$Props.PSObject.Properties[$Name]</c> threw "The property
/// 'Properties' cannot be found on this object" (Visual C++ v14 x86, after its installer had already succeeded).
/// And two scripts fell back from HKLM to <c>HKCU:</c> to look for a per-user install: as SYSTEM that hive holds no
/// user's installs, the empty result passed as a parameter arrived as <c>$null</c>, <c>@($null)</c> is one element,
/// and <c>$_.Key</c> threw "The property 'Key' cannot be found on this object" (Docker Desktop, DBeaver).
/// </para>
/// <para>
/// Text matching, not data flow, and it errs towards accepting: a variable counts as checked if a <c>$null</c>
/// comparison, <c>-not $x</c>, <c>!$x</c> or <c>if ($x)</c> names it anywhere in the script, and the automatic
/// variables (<c>$_</c>, <c>$PSItem</c>, <c>$this</c>) are not checked. Comment lines and comment blocks are skipped.
/// Not used at signing, so a hand-written script a person has reviewed is never refused by it.
/// </para>
/// </remarks>
public static class StrictModePropertyCheck
{
    private static readonly Regex PropertiesRead = new(@"\$(?:script:|local:)?(\w+)\.PSObject\.Properties\b", RegexOptions.IgnoreCase);

    private static readonly Regex CurrentUserHive = new(@"\bHKCU:|\bHKEY_CURRENT_USER\b", RegexOptions.IgnoreCase);

    private static readonly HashSet<string> AutomaticVariables = new(StringComparer.OrdinalIgnoreCase) { "_", "PSItem", "this" };

    /// <summary>One line per problem, each naming the script line and the fix; empty when there is none.</summary>
    public static IReadOnlyList<string> FindProblems(string script)
    {
        var lines = CodeLines(script).ToList();
        var code = string.Join("\n", lines.Select(line => line.Text));
        var problems = new List<string>();
        var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (lineNumber, text) in lines)
        {
            foreach (Match read in PropertiesRead.Matches(text))
            {
                var name = read.Groups[1].Value;
                if (AutomaticVariables.Contains(name) || IsNullChecked(code, name) || !reported.Add(name))
                {
                    continue;
                }

                problems.Add(
                    $"Line {lineNumber}: ${name}.PSObject.Properties is read, but ${name} is never checked for $null. Under " +
                    "Set-StrictMode -Version Latest, $null.PSObject.Properties throws \"The property 'Properties' cannot be " +
                    "found on this object\". Get-ItemProperty returns nothing for a registry key with no values, and every " +
                    "PC's Uninstall key has several (AddressBook, IE40). Return early when it is $null, or read registry " +
                    "values with the key's own GetValue('Name'), which returns $null for a missing value.");
            }

            if (CurrentUserHive.IsMatch(text))
            {
                problems.Add(
                    $"Line {lineNumber}: HKCU: is read, but every mode except --update-version runs as SYSTEM, whose HKCU: is " +
                    "SYSTEM's own hive: it holds no signed-in user's installs. Manage machine-wide (HKLM) installs only. If " +
                    "--update finds none, fail with a message that says so.");
            }
        }

        return problems;
    }

    private static bool IsNullChecked(string code, string name)
    {
        var variable = @"\$(?:script:|local:)?" + Regex.Escape(name) + @"\b";
        var checks = new[]
        {
            @"\$null\s*-(?:c|i)?(?:eq|ne)\s*" + variable,
            variable + @"\s*-(?:c|i)?(?:eq|ne)\s*\$null",
            @"-not\s+" + variable,
            @"!\s*" + variable,
            @"\b(?:if|elseif|while)\s*\(\s*" + variable + @"\s*\)",
        };
        return checks.Any(pattern => Regex.IsMatch(code, pattern, RegexOptions.IgnoreCase));
    }

    /// <summary>The script's lines with comments taken out: <c>&lt;# #&gt;</c> blocks, and lines that start with <c>#</c>.</summary>
    private static IEnumerable<(int LineNumber, string Text)> CodeLines(string script)
    {
        var inBlock = false;
        var lineNumber = 0;
        foreach (var raw in script.Replace("\r\n", "\n").Split('\n'))
        {
            lineNumber++;
            var text = raw;
            if (inBlock)
            {
                var end = text.IndexOf("#>", StringComparison.Ordinal);
                if (end < 0)
                {
                    continue;
                }

                inBlock = false;
                text = text[(end + 2)..];
            }

            var start = text.IndexOf("<#", StringComparison.Ordinal);
            if (start >= 0)
            {
                var end = text.IndexOf("#>", start + 2, StringComparison.Ordinal);
                if (end < 0)
                {
                    inBlock = true;
                    text = text[..start];
                }
                else
                {
                    text = text[..start] + text[(end + 2)..];
                }
            }

            if (text.TrimStart().StartsWith('#'))
            {
                continue;
            }

            yield return (lineNumber, text);
        }
    }
}
