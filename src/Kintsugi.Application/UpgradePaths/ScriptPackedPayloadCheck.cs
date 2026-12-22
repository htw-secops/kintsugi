using System.Text.RegularExpressions;

namespace Kintsugi.Application.UpgradePaths;

/// <summary>
/// Says whether a script hides its code in a packed blob. Antivirus (an AMSI verdict,
/// "ScriptContainedMaliciousContent") blocks such a script before a line of it runs, so one that carries
/// a packed payload cannot be signed here and the AI is asked to write it as plain text. On 19 Dec 2026 a
/// repair script whose new lines were a gzip blob decoded at run time was blocked that way.
/// </summary>
/// <remarks>
/// A script is packed when it contains <c>FromBase64String</c> and, anywhere, <c>GZipStream</c>,
/// <c>DeflateStream</c> or <c>IO.Compression</c>; or when it runs PowerShell with <c>-EncodedCommand</c>,
/// <c>-enc</c>, <c>-ec</c> or <c>-e</c> followed by a base64 word of 100 characters or more. Comments are
/// removed first with <see cref="ScriptDownloadCheck"/>'s own reader, so a packed word inside a comment is
/// not code. Base64 alone (a certificate, say) is fine. The encoded-command form is matched on the
/// option and its long word alone, not on the word "powershell" being on the line, so a script that
/// reaches PowerShell through a variable is caught too.
/// </remarks>
public static class ScriptPackedPayloadCheck
{
    /// <summary>The sentence a refusal carries.</summary>
    public const string Reason =
        "The script carries a packed payload (base64 + compression, or an encoded command). Antivirus blocks that before the script runs; write it as plain text.";

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    private const RegexOptions Insensitive = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private static readonly Regex Base64Decode = new(@"FromBase64String", Insensitive, MatchTimeout);

    private static readonly Regex Compression = new(@"GZipStream|DeflateStream|IO\.Compression", Insensitive, MatchTimeout);

    private static readonly Regex EncodedCommand = new(
        @"(?<![\w-])-(?:EncodedCommand|enc|ec|e)\s+[""']?[A-Za-z0-9+/]{100,}",
        Insensitive, MatchTimeout);

    /// <summary>The refusal sentence when <paramref name="script"/> is packed, otherwise null. A null or blank
    /// script is not packed. A script this check cannot read (a regex timeout) is refused: failing open would
    /// make an odd script the easiest to sign.</summary>
    public static string? Analyze(string? script, ScriptLanguage language)
    {
        if (string.IsNullOrWhiteSpace(script))
        {
            return null;
        }

        try
        {
            var code = ScriptDownloadCheck.StripComments(script, language);
            var packed = (Base64Decode.IsMatch(code) && Compression.IsMatch(code)) || EncodedCommand.IsMatch(code);
            return packed ? Reason : null;
        }
        catch (Exception)
        {
            return Reason;
        }
    }
}
