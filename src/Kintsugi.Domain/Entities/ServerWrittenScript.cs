using System.Text.RegularExpressions;
using Kintsugi.Domain.Common;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// A script text that some build of this server wrote for a package manager's bucket, recorded by its
/// content hash. It is how the server tells its own earlier output from a text a person edited and
/// signed: <c>SignServerWrittenScriptsCommand</c> replaces and signs a bucket's signed script by
/// itself only when that script's hash is here, and leaves any other text for a person to Take and
/// Sign on the Upgrade Scripts screen.
/// </summary>
/// <remarks>
/// Each build records the hash of what it writes when it starts. <c>CreatedAtUtc</c> is when this
/// server first saw that text. The texts that were live before this table existed were seeded by
/// the migration that made it, after each was matched to an earlier build's output.
/// </remarks>
public partial class ServerWrittenScript : BaseEntity
{
    /// <summary>Lowercase hex SHA-256 of the script's UTF-8 bytes, as <c>ScriptContentHash.Of</c> computes it.</summary>
    public string Sha256 { get; private set; } = default!;

    /// <summary>The package manager's bucket the text was written for, such as <c>pm:winget</c>.</summary>
    public string Platform { get; private set; } = default!;

    private ServerWrittenScript()
    {
    }

    public static ServerWrittenScript Record(string sha256, string platform)
    {
        if (string.IsNullOrWhiteSpace(sha256) || !Sha256Hex().IsMatch(sha256))
        {
            throw new DomainException("A server-written script is recorded by its lowercase hex SHA-256.");
        }

        if (string.IsNullOrWhiteSpace(platform))
        {
            throw new DomainException("A server-written script needs the bucket it was written for.");
        }

        return new ServerWrittenScript { Sha256 = sha256, Platform = platform };
    }

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Sha256Hex();
}
