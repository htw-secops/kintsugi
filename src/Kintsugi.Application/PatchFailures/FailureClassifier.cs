namespace Kintsugi.Application.PatchFailures;

/// <summary>
/// Sorts a failing script's captured output into a short reason class, by plain text rules. Every
/// rule lives in <see cref="Rules"/> below — one table, edited in one place — so adding a pattern
/// is a one-line change and the order of the table is the order of precedence.
/// </summary>
/// <remarks>
/// Deliberately rule-based and local: it runs on every failure report, costs nothing and never
/// leaves the server. It only names a class ("looks like a network or certificate problem"); it
/// never decides that a failure is harmless — that is <see cref="PatchFailureReconciler"/>'s job,
/// and it needs inventory evidence, not wording.
/// </remarks>
public static class FailureClassifier
{
    public const string BlockedByPolicy = "BlockedByPolicy";
    public const string NetworkOrCertificate = "NetworkOrCertificate";
    public const string PermissionDenied = "PermissionDenied";
    public const string DiskSpace = "DiskSpace";
    public const string FileInUse = "FileInUse";
    public const string PackageSourceUnavailable = "PackageSourceUnavailable";
    public const string NoApplicableUpdate = "NoApplicableUpdate";
    public const string ScriptError = "ScriptError";

    /// <summary>(category, case-insensitive fragments). First matching row wins.</summary>
    /// <remarks>
    /// <see cref="NoApplicableUpdate"/> is **last**, so a real error in the output always outranks a
    /// benign sentence printed beside it (a brew dependency warning before a real failure). Its
    /// fragments are only the ones that say there was nothing to do; "already installed" is gone, since
    /// it also matches MSI error 1638 ("Another version of this product is already installed"). And
    /// "no installed package found matching" is winget not finding the package at all (a Store id asked
    /// of the winget source gives exactly that), so it belongs with the source problems, not here.
    /// "No such file or directory" is gone too: it is any bash bug, and left unclassified it is eligible
    /// for the AI fallback instead of being mislabelled as a missing package source.
    /// <see cref="BlockedByPolicy"/> is **first**: the PC's own policy (Smart App Control, AppLocker,
    /// Software Restriction) refused the installer, MSI 1625 with log note 1718. The HTW Capture script's
    /// 1625 message says "allow the publisher certificate", which read as a network fault (Dec 2026).
    /// </remarks>
    private static readonly (string Category, string[] Fragments)[] Rules =
    {
        (BlockedByPolicy, new[] { "returning 1625", "exit 1625", "exit code: 1625", "error 1625", "0x80070659", "note: 1: 1718 ", "forbidden by system policy", "system policy forbids", "smart app control" }),
        (NetworkOrCertificate, new[] { "0x80072ee7", "0x80072efd", "0x80072f8f", "0x80072ee2", "0x80072eff", "0x80072f19", "0x80072f78", "ssl", "certificate", "could not resolve host", "name or service not known", "timed out", "connection refused", "network is unreachable", "unable to connect" }),
        (PermissionDenied, new[] { "access is denied", "permission denied", "0x80070005", "operation not permitted", "not permitted" }),
        (DiskSpace, new[] { "no space left", "not enough space", "insufficient disk", "0x80070070" }),
        (FileInUse, new[] { "being used by another process", "application is running", "close the application", "is currently running", "0x80070020" }),
        (PackageSourceUnavailable, new[] { "source reset", "msstore", "failed when opening source", "no packages found", "could not find package", "no installed package found matching" }),
        (NoApplicableUpdate, new[] { "no applicable update", "no newer package versions", "no available upgrade", "is up to date" }),
    };

    /// <summary>What the AI fallback may answer with — every rule category but <see cref="BlockedByPolicy"/> (not
    /// <see cref="ScriptError"/>, which is "nothing matched"). Anything else it says is discarded.</summary>
    /// <remarks>A policy block is named only by its exit code or log note. Offered to the AI, it was picked for Windows
    /// updates held back by a metered connection ("REPAIR_BLOCKED", Dec 2026).</remarks>
    public static readonly IReadOnlyList<string> AiCategories =
        Rules.Select(r => r.Category).Where(c => c != BlockedByPolicy).Distinct().ToList();

    /// <summary>The first matching category, or <see cref="ScriptError"/> when the output says
    /// something but nothing matched, or null when there is no output to read.</summary>
    public static string? Classify(string? details)
    {
        if (string.IsNullOrWhiteSpace(details))
        {
            return null;
        }

        foreach (var (category, fragments) in Rules)
        {
            foreach (var fragment in fragments)
            {
                if (details.Contains(fragment, StringComparison.OrdinalIgnoreCase))
                {
                    return category;
                }
            }
        }

        return ScriptError;
    }
}
