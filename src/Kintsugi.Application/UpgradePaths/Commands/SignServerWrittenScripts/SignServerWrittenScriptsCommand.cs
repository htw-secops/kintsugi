using MediatR;

namespace Kintsugi.Application.UpgradePaths.Commands.SignServerWrittenScripts;

/// <summary>
/// Puts the script this build writes onto every package-manager bucket whose signed script an earlier
/// build of this server wrote, and signs it: what Take and then Sign on the Upgrade Scripts screen did
/// by hand. Run when the server starts, so a deploy that changes a <c>*UpgradeScript.Build</c> body
/// reaches the fleet without anyone pressing anything.
/// </summary>
/// <remarks>
/// The owner decided this on 10 Dec 2026 (IP-970). Until then every server-written fix waited for a
/// person to press Take and Sign after the deploy, and on that day all five managers' newer scripts were
/// waiting, so winget fixes merged on 8 and 9 Dec had reached no PC. The text is the server's own
/// output from code that was reviewed on its pull request and deployed on an approved deploy pull
/// request, and nobody reads 50 KB of PowerShell again before pressing Sign.
///
/// It replaces only a text in <see cref="Kintsugi.Domain.Entities.ServerWrittenScript"/>, so a script a
/// person edited and signed stays exactly as it is and still waits for Take and Sign. It never signs a
/// bucket nothing was ever signed in (the first script per manager), and never touches an AI-written
/// script: those are per-application rows outside the package-manager buckets.
/// </remarks>
/// <param name="SignedBy">Recorded with the approval, where a person's sign records their name.</param>
public record SignServerWrittenScriptsCommand(string SignedBy) : IRequest<SignServerWrittenScriptsResult>;

/// <param name="Signed">The buckets whose newer script was taken and signed.</param>
/// <param name="Notes">Why a bucket with a newer script was left for a person, one line each.</param>
public record SignServerWrittenScriptsResult(IReadOnlyList<string> Signed, IReadOnlyList<string> Notes);
