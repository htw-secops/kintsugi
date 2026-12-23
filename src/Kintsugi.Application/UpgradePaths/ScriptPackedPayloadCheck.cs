using System.Text.RegularExpressions;

namespace Kintsugi.Application.UpgradePaths;

/// <summary>
/// Says whether a script hides its code in a packed blob. Antivirus (an AMSI verdict,
/// "ScriptContainedMaliciousContent") blocks such a script before a line of it runs, so one that carries
/// a packed payload cannot be signed here and the AI is asked to write it as plain text. On 19 Dec 2026 a
/// repair script whose new lines were a gzip blob decoded at run time was blocked that way.
/// </summary>
/// <remarks>
/// A script is packed when it contains <c>FromBase64String</c> (or <c>FromBase64CharArray</c>) and, anywhere, a
/// compression stream class (<c>GZipStream</c>, <c>DeflateStream</c>, <c>ZLibStream</c> or <c>BrotliStream</c>);
/// or, for a PowerShell script, when it passes <c>-EncodedCommand</c> a base64 word of 100 characters or more. The option
/// is read as PowerShell reads it: any prefix of <c>EncodedCommand</c> (<c>-e</c>, <c>-en</c>, <c>-enc</c> ...) or
/// <c>-ec</c>, introduced by <c>-</c>, <c>/</c>, an en dash or an em dash, with a backtick line continuation allowed
/// before the word. Comments are removed first with <see cref="ScriptDownloadCheck"/>'s own reader, so a packed word
/// inside a comment is not code. Base64 alone (a certificate) and <c>IO.Compression.ZipFile</c> alone are fine, and
/// bash is never read for the encoded-command form (<c>grep -e</c> and <c>[ -e path ]</c> are not one). The
/// encoded-command form is matched on the option and its long word alone, not on the word "powershell" being on the
/// line, because a variable-held executable is common.
/// <para>
/// The rule only has to catch a script packed by accident: signers are trusted people and AMSI stays the real control, so
/// a deliberately split or concatenated blob is not chased.
/// </para>
/// </remarks>
public static class ScriptPackedPayloadCheck
{
    /// <summary>The sentence a refusal carries.</summary>
    public const string Reason =
        "The script carries a packed payload (base64 + compression, or an encoded command). Antivirus blocks that before the script runs; write it as plain text.";

    /// <summary>The sentence when the check ran out of time reading the script. The script is refused: failing open
    /// would make an odd script the easiest to sign.</summary>
    public const string TooUnusualReason =
        "This script could not be checked for a packed payload (it is too large or too unusual), so it cannot be treated as safe to sign.";

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    private const RegexOptions Insensitive = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private static readonly Regex Base64Decode = new(@"FromBase64(?:String|CharArray)", Insensitive, MatchTimeout);

    private static readonly Regex Compression = new(@"GZipStream|DeflateStream|ZLibStream|BrotliStream", Insensitive, MatchTimeout);

    // Every prefix of "EncodedCommand" (-e, -en, -enc ...) plus the "ec" PowerShell also accepts.
    private static readonly string OptionNames = string.Join("|", Enumerable.Range(1, "EncodedCommand".Length).Select(n => "EncodedCommand"[..n]).Append("ec"));

    private static readonly Regex EncodedCommand = new(
        @"(?<=^|[\s'""(;])[-/\u2013\u2014](?:" + OptionNames + @")(?:[ \t]|`\r?\n)+[""']?[A-Za-z0-9+/]{100,}",
        Insensitive | RegexOptions.Multiline, MatchTimeout);

    /// <summary>The refusal sentence when <paramref name="script"/> is packed (or cannot be read), otherwise null.
    /// A null or blank script is not packed.</summary>
    public static string? Analyze(string? script, ScriptLanguage language)
    {
        if (string.IsNullOrWhiteSpace(script))
        {
            return null;
        }

        try
        {
            var code = ScriptDownloadCheck.StripComments(script, language);
            var packed = (Base64Decode.IsMatch(code) && Compression.IsMatch(code))
                || (language == ScriptLanguage.PowerShell && EncodedCommand.IsMatch(code));
            return packed ? Reason : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return TooUnusualReason;
        }
        catch (Exception ex)
        {
            return $"This script could not be checked for a packed payload ({ex.GetType().Name}), so it cannot be treated as safe to sign.";
        }
    }
}
