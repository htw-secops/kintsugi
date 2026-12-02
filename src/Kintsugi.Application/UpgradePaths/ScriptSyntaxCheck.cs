using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Kintsugi.Application.UpgradePaths;

/// <summary>
/// Refuses a script that stops mid-statement: an unclosed brace, bracket, parenthesis, string, here-string
/// or comment, or a last statement that runs on past the end (a trailing pipe, comma or line continuation).
/// Run before a script is saved, signed, adopted or blessed, and on every AI draft, so a script can no longer
/// reach a signature in a state its own interpreter would not even parse.
/// </summary>
/// <remarks>
/// <para>
/// This exists because five AI-drafted Windows scripts were signed on 2026-12-01 ending at
/// <c>if ($null -eq $prop) {</c>, <c>Write-O</c> and the like. They were drafted before the engine refused a
/// reply that stopped at its output limit and before PSScriptAnalyzer's run was told to report parse
/// errors (both 2026-11-25), and nothing at signing looked at the text's shape at all, so a human
/// reviewing hundreds of lines had to spot a missing tail by eye. See src/CLAUDE.md, "A script that stops
/// mid-statement cannot be signed".
/// </para>
/// <para>
/// PowerShell is checked here in-process, with a scanner that knows only what balance needs: strings
/// (single, double with <c>$( )</c> inside, here-strings, and the typographic quotes PowerShell treats as
/// quotes), comments, <c>${ }</c> names and the backtick escape. It cannot tell a command name cut
/// mid-word at the top level (<c>Write-O</c> outside any block) from a real one, and it reads a double-quoted
/// here-string's body as text, so a <c>$(</c> left open inside one passes; PSScriptAnalyzer and the reviewer
/// are still the checks for those. Both limits err towards accepting, never towards refusing a whole script.
/// <c>ScriptSyntaxCheckTests</c> runs it over every server-written and approved script for that reason.
/// Bash is checked by <c>bash -n</c>, which parses without running
/// anything and is in the API image because bash scripts run there. A server without bash fails closed:
/// a script nothing could check is not one to sign.
/// </para>
/// </remarks>
public static class ScriptSyntaxCheck
{
    private static readonly TimeSpan BashTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Null when the script is whole; otherwise a sentence saying what is wrong and what to do,
    /// shown to the administrator as it is and handed to the AI's repair pass.</summary>
    public static async Task<string?> FindProblemAsync(string script, ScriptLanguage language, CancellationToken cancellationToken)
    {
        var detail = language == ScriptLanguage.PowerShell
            ? PowerShellProblem(script)
            : await BashProblemAsync(script, cancellationToken);

        return detail is null
            ? null
            : $"The script is cut off or malformed ({detail}), so it cannot be saved or signed. A script that "
              + "stops mid-statement is what an AI reply cut off at its output limit looks like: generate it again, "
              + "or finish it by hand.";
    }

    private static bool IsSingleQuote(char c) => c is '\'' or '‘' or '’' or '‚' or '‛';

    private static bool IsDoubleQuote(char c) => c is '"' or '“' or '”' or '„';

    private readonly record struct Frame(char Close, int Line, bool ResumesString);

    /// <summary>What is unclosed or left hanging at the end of a PowerShell script, or null.</summary>
    public static string? PowerShellProblem(string script)
    {
        // A frame with Close == '"' is a double-quoted string; any other is a bracket. A bracket opened by
        // `$(` inside a string returns to that string when it closes.
        var frames = new Stack<Frame>();
        var line = 1;
        var lastCode = '\0';
        var i = 0;
        var n = script.Length;

        while (i < n)
        {
            var c = script[i];

            if (frames.TryPeek(out var top) && top.Close == '"')
            {
                if (c == '`' && i + 1 < n)
                {
                    if (script[i + 1] == '\n')
                    {
                        line++;
                    }

                    i += 2;
                }
                else if (IsDoubleQuote(c))
                {
                    if (i + 1 < n && IsDoubleQuote(script[i + 1]))
                    {
                        i += 2;
                    }
                    else
                    {
                        frames.Pop();
                        lastCode = '"';
                        i++;
                    }
                }
                else if (c == '$' && i + 1 < n && script[i + 1] == '(')
                {
                    frames.Push(new Frame(')', line, ResumesString: true));
                    i += 2;
                }
                else
                {
                    if (c == '\n')
                    {
                        line++;
                    }

                    i++;
                }

                continue;
            }

            if (c == '\n')
            {
                line++;
                i++;
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '<' && i + 1 < n && script[i + 1] == '#')
            {
                var end = script.IndexOf("#>", i + 2, StringComparison.Ordinal);
                if (end < 0)
                {
                    return $"a block comment opened on line {line} is never closed";
                }

                line += CountNewlines(script, i, end);
                i = end + 2;
                continue;
            }

            // A comment starts a token; `foo#bar` in argument mode is one word.
            if (c == '#' && (i == 0 || char.IsWhiteSpace(script[i - 1]) || ";(){}|,=".Contains(script[i - 1])))
            {
                while (i < n && script[i] != '\n')
                {
                    i++;
                }

                continue;
            }

            if (c == '@' && i + 1 < n && (IsSingleQuote(script[i + 1]) || IsDoubleQuote(script[i + 1])) && RestOfLineIsBlank(script, i + 2))
            {
                // The terminator is the quote and `@` at the very start of a line.
                var quoteIsSingle = IsSingleQuote(script[i + 1]);
                var opened = line;
                var j = script.IndexOf('\n', i);
                var closed = -1;
                while (j >= 0 && j + 2 < n)
                {
                    if ((quoteIsSingle ? IsSingleQuote(script[j + 1]) : IsDoubleQuote(script[j + 1])) && script[j + 2] == '@')
                    {
                        closed = j + 3;
                        break;
                    }

                    j = script.IndexOf('\n', j + 1);
                }

                if (closed < 0)
                {
                    return $"a here-string opened on line {opened} is never closed";
                }

                line += CountNewlines(script, i, closed);
                lastCode = '@';
                i = closed;
                continue;
            }

            if (IsSingleQuote(c))
            {
                var opened = line;
                var j = i + 1;
                while (true)
                {
                    if (j >= n)
                    {
                        return $"a string opened on line {opened} is never closed";
                    }

                    if (IsSingleQuote(script[j]))
                    {
                        if (j + 1 < n && IsSingleQuote(script[j + 1]))
                        {
                            j += 2;
                            continue;
                        }

                        break;
                    }

                    if (script[j] == '\n')
                    {
                        line++;
                    }

                    j++;
                }

                lastCode = '\'';
                i = j + 1;
                continue;
            }

            if (IsDoubleQuote(c))
            {
                frames.Push(new Frame('"', line, ResumesString: false));
                i++;
                continue;
            }

            if (c == '$' && i + 1 < n && script[i + 1] == '{')
            {
                var end = script.IndexOf('}', i + 2);
                if (end < 0)
                {
                    return $"a ${{...}} variable name opened on line {line} is never closed";
                }

                line += CountNewlines(script, i, end);
                lastCode = '}';
                i = end + 1;
                continue;
            }

            if (c == '`')
            {
                // An escape, or a line continuation when it ends the line.
                lastCode = '`';
                if (i + 1 < n && script[i + 1] == '\n')
                {
                    line++;
                }
                else if (i + 1 < n && script[i + 1] == '\r' && i + 2 < n && script[i + 2] == '\n')
                {
                    line++;
                    i++;
                }
                else if (i + 1 < n)
                {
                    lastCode = script[i + 1];
                }

                i += 2;
                continue;
            }

            switch (c)
            {
                case '(':
                    frames.Push(new Frame(')', line, ResumesString: false));
                    break;
                case '[':
                    frames.Push(new Frame(']', line, ResumesString: false));
                    break;
                case '{':
                    frames.Push(new Frame('}', line, ResumesString: false));
                    break;
                case ')' or ']' or '}':
                    if (!frames.TryPop(out var frame))
                    {
                        return $"'{c}' on line {line} closes nothing";
                    }

                    if (frame.Close != c)
                    {
                        return $"'{c}' on line {line} does not close the '{OpenerOf(frame.Close)}' opened on line {frame.Line}";
                    }

                    break;
            }

            lastCode = c;
            i++;
        }

        if (frames.TryPeek(out var unclosed))
        {
            return unclosed.Close == '"'
                ? $"a string opened on line {unclosed.Line} is never closed"
                : $"the '{OpenerOf(unclosed.Close)}' opened on line {unclosed.Line} is never closed";
        }

        // Each of these needs something after it, so a script ending on one was cut off.
        return lastCode is '|' or ',' or '`' or '&' or '='
            ? $"the last statement ends with '{lastCode}', so it carries on past the end of the script"
            : null;
    }

    private static char OpenerOf(char close) => close switch { ')' => '(', ']' => '[', _ => '{' };

    private static int CountNewlines(string text, int from, int to)
    {
        var count = 0;
        for (var k = from; k < to && k < text.Length; k++)
        {
            if (text[k] == '\n')
            {
                count++;
            }
        }

        return count;
    }

    private static bool RestOfLineIsBlank(string text, int from)
    {
        for (var k = from; k < text.Length && text[k] != '\n'; k++)
        {
            if (!char.IsWhiteSpace(text[k]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>What <c>bash -n</c> objects to, or null. <c>-n</c> reads and parses without executing
    /// anything, so the script never runs here.</summary>
    private static async Task<string?> BashProblemAsync(string script, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo("bash")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };
        startInfo.ArgumentList.Add("-n");

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Win32Exception)
        {
            return "bash is not installed on this server, so its syntax could not be checked";
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(BashTimeout);
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.StandardInput.WriteAsync(script.AsMemory(), timeout.Token);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // bash stopped reading at a syntax error before taking the whole script; its exit says why.
            }

            await process.WaitForExitAsync(timeout.Token);
            await stdout;
            var errors = (await stderr).Trim();

            // A here-document cut off before its delimiter is only a warning to bash -n, exit 0 included.
            if (process.ExitCode == 0 && !errors.Contains("end-of-file", StringComparison.Ordinal))
            {
                return null;
            }

            var first = errors.Split('\n', 2)[0].Trim();
            return first.Length == 0 ? $"bash -n exited with code {process.ExitCode}" : $"bash -n says: {first}";
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Already gone.
            }

            return $"bash -n did not finish within {BashTimeout.TotalSeconds:0} seconds, so its syntax could not be checked";
        }
    }
}
