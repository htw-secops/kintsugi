using System.Text.RegularExpressions;

namespace Kintsugi.Application.UpgradePaths;

/// <summary>
/// Finds what stops a Windows script from working under Windows PowerShell 5.1, which is what the Windows agent
/// runs every mode but <c>--update-version</c> with (<c>powershell.exe</c>; see the Windows agent's
/// <c>upgrade.rs</c>): PowerShell 7-only parameters, and an <c>Invoke-WebRequest</c> without
/// <c>-UseBasicParsing</c>. Run on every AI draft by <c>AiUpgradePathResearchClient.ValidateScriptAsync</c>, whose
/// repair pass gets the findings.
/// </summary>
/// <remarks>
/// <para>
/// Both defects pass every other check. The server runs <c>--update-version</c> under <c>pwsh</c>, where they work,
/// so the script reports a new version and looks patchable while every <c>--update</c> on a PC fails. IP-1165
/// (2026-12-11) found six approved or proposed scripts like that. The research prompt itself had told the model
/// to use <c>-SkipHttpErrorCheck</c>.
/// </para>
/// <para>
/// This is text matching, not parsing, and it errs towards accepting. A line is skipped when it is a comment, and
/// <c>Invoke-WebRequest</c> counts only when followed by a parameter or a splat, so a message that merely names it
/// is not a finding. A splatted call is accepted when <c>UseBasicParsing</c> appears anywhere in the script. A
/// 7-only parameter is refused even behind a <c>$PSVersionTable</c> check: the prompt asks for code that works in
/// both, which is simpler to review than two paths. Not used at signing, because approved scripts that guard
/// a 7-only call by version would then be refused there for no fault.
/// </para>
/// </remarks>
public static class WindowsPowerShellCompatibilityCheck
{
    private static readonly (Regex Pattern, string Name)[] PowerShell7Only =
    {
        (new Regex(@"(?<![\w-])-SkipHttpErrorCheck\b", RegexOptions.IgnoreCase), "-SkipHttpErrorCheck"),
        (new Regex(@"(?<![\w-])-SkipCertificateCheck\b", RegexOptions.IgnoreCase), "-SkipCertificateCheck"),
        (new Regex(@"(?<![\w-])-SkipHeaderValidation\b", RegexOptions.IgnoreCase), "-SkipHeaderValidation"),
        (new Regex(@"(?<![\w-])-ResponseHeadersVariable\b", RegexOptions.IgnoreCase), "-ResponseHeadersVariable"),
        (new Regex(@"(?<![\w-])-StatusCodeVariable\b", RegexOptions.IgnoreCase), "-StatusCodeVariable"),
        (new Regex(@"\bConvertFrom-Json\b[^\r\n|;]*-AsHashtable\b", RegexOptions.IgnoreCase), "ConvertFrom-Json -AsHashtable"),
        (new Regex(@"(\bForEach-Object\b|(?<![\w$])%)\s+-Parallel\b", RegexOptions.IgnoreCase), "ForEach-Object -Parallel"),
    };

    // A call, not a mention: the command name followed by a parameter or a splat.
    private static readonly Regex WebRequestCall = new(@"(?<![\w-])(Invoke-WebRequest|iwr)\s+[-@]", RegexOptions.IgnoreCase);

    private static readonly Regex BasicParsing = new(@"-UseBasicParsing\b", RegexOptions.IgnoreCase);

    /// <summary>One line per problem, each naming the script line and the fix; empty when there is none.</summary>
    public static IReadOnlyList<string> FindProblems(string script)
    {
        var problems = new List<string>();
        var splatsAllowed = script.Contains("UseBasicParsing", StringComparison.OrdinalIgnoreCase);

        foreach (var (lineNumber, text) in Statements(script))
        {
            foreach (var (pattern, name) in PowerShell7Only)
            {
                if (pattern.IsMatch(text))
                {
                    problems.Add(
                        $"Line {lineNumber}: {name} exists only in PowerShell 7, but the agent runs this script under Windows " +
                        "PowerShell 5.1, so this line fails on every PC. To read a redirect without following it, use " +
                        "[System.Net.HttpWebRequest] with AllowAutoRedirect = $false and read $response.Headers['Location'].");
                }
            }

            foreach (Match call in WebRequestCall.Matches(text))
            {
                var rest = text[call.Index..];
                var splatted = text[(call.Index + call.Length - 1)..].StartsWith('@');
                if (!BasicParsing.IsMatch(rest) && !(splatted && splatsAllowed))
                {
                    problems.Add(
                        $"Line {lineNumber}: Invoke-WebRequest without -UseBasicParsing. Under Windows PowerShell 5.1 " +
                        "running as SYSTEM it fails, because Internet Explorer's engine is not set up for SYSTEM. Add " +
                        "-UseBasicParsing.");
                }
            }
        }

        return problems;
    }

    /// <summary>
    /// The script's lines with comments dropped and backtick continuations joined, each with the number of the
    /// line it starts on. A <c>&lt;# #&gt;</c> block is dropped whole; a <c>#</c> after code on a line is kept,
    /// because telling it from one inside a string would take a parser, and keeping it only errs towards
    /// accepting (a <c>-UseBasicParsing</c> in a trailing comment would be counted).
    /// </summary>
    private static IEnumerable<(int Line, string Text)> Statements(string script)
    {
        var lines = script.Replace("\r\n", "\n").Split('\n');
        var inBlockComment = false;
        var start = 0;
        var buffer = new System.Text.StringBuilder();

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];

            if (inBlockComment)
            {
                var close = line.IndexOf("#>", StringComparison.Ordinal);
                if (close < 0) continue;
                inBlockComment = false;
                line = line[(close + 2)..];
            }

            var open = line.IndexOf("<#", StringComparison.Ordinal);
            if (open >= 0)
            {
                var close = line.IndexOf("#>", open + 2, StringComparison.Ordinal);
                if (close < 0)
                {
                    inBlockComment = true;
                    line = line[..open];
                }
                else
                {
                    line = line[..open] + line[(close + 2)..];
                }
            }

            if (line.TrimStart().StartsWith('#')) line = string.Empty;

            if (buffer.Length == 0) start = i + 1;
            var trimmed = line.TrimEnd();
            if (trimmed.EndsWith('`'))
            {
                buffer.Append(trimmed[..^1]).Append(' ');
                continue;
            }

            buffer.Append(line);
            yield return (start, buffer.ToString());
            buffer.Clear();
        }

        if (buffer.Length > 0) yield return (start, buffer.ToString());
    }
}
