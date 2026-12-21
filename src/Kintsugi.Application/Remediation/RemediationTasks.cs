using Kintsugi.Application.Autonomy;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Remediation;

/// <summary>What the task list is made from, each already worked out by the screen that owns it.</summary>
public record RemediationInputs(
    IReadOnlyList<ExposedApplicationDto> Applications,
    int? DevicesWithExploitedCve,
    int MappingsAwaitingReview,
    int ScriptsToSign,
    IReadOnlyList<AutonomyCauseDto> Causes);

/// <summary>
/// Turns what Kintsugi already knows into tasks an administrator can start. One rule, here: exploited first, then
/// how bad, and each task names its fix. It never invents a due date, because nothing records one for an
/// application's CVE; the order is the priority.
/// </summary>
public static class RemediationTasks
{
    /// <summary>Who a task is closed by when the check finds the problem gone and nobody had started it.</summary>
    public const string CheckOwner = "Kintsugi check";

    // "Done today" is the administrators' day, which is Sydney's, not the UTC day (that turns over at 11:00 or 10:00 there).
    private static readonly TimeZoneInfo Sydney = TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney");

    private static DateTime Day(DateTimeOffset moment) => TimeZoneInfo.ConvertTime(moment, Sydney).Date;

    public static IReadOnlyList<RemediationTaskDto> Build(
        RemediationInputs input,
        IReadOnlyList<RemediationTaskState> states,
        DateTimeOffset now)
    {
        var candidates = new List<RemediationTaskDto>();

        if (input.DevicesWithExploitedCve is int count && count > 0)
        {
            candidates.Add(Open("devices:kev", "now", "kev", $"Fix exploited CVEs on {Plural(count, "device")}",
                "An exploited (KEV) CVE is open on them", Plural(count, "device"), "Open Devices affected", "devices"));
        }

        foreach (var a in input.Applications)
        {
            var kind = a.KnownExploited ? "kev" : "cve";
            var group = a.KnownExploited ? "now"
                : a.Criticality is ExposureCriticality.Critical or ExposureCriticality.High ? "next"
                : "later";
            var (title, fix, fixKind) = a.Route switch
            {
                ExposureRoute.KintsugiPatches => ($"Update {a.ApplicationName}", "Patch now", "patch"),
                ExposureRoute.ManagedElsewhere => ($"Ask {a.Owner ?? "its owner"} to fix {a.ApplicationName}", "Copy list, contact vendor", "vendor"),
                ExposureRoute.NoUpgradePath => ($"Find a fix or an owner for {a.ApplicationName}", "Name an owner", "owner"),
                _ => ($"Find an update path for {a.ApplicationName}", "Find upgrade paths", "research"),
            };
            var why = a.WorstCveId is null ? Plural(a.CveCount, "CVE") : $"{a.WorstCveId}{(a.CveCount > 1 ? $" and {a.CveCount - 1} more" : "")}";
            candidates.Add(Open("app:" + a.ApplicationName.ToLowerInvariant(), group, kind, title, why, Plural(a.HostCount, "device"), fix, fixKind) with
            {
                Target = a.ApplicationName,
                // Nothing left for a person to do: the script is signed and agents run it. It leaves the list by itself when the CVEs go.
                Status = a.FixApproved ? "waiting" : "open",
            });
        }

        if (input.MappingsAwaitingReview > 0)
        {
            candidates.Add(Open("mapping:awaiting", "next", "mapping", $"Confirm {Plural(input.MappingsAwaitingReview, "CVE mapping")}",
                "Not checked for CVEs until somebody confirms what they are", Plural(input.MappingsAwaitingReview, "application"), "Approve mappings", "mapping"));
        }

        if (input.ScriptsToSign > 0)
        {
            candidates.Add(Open("scripts:unsigned", "next", "script", $"Review and sign {Plural(input.ScriptsToSign, "script")}",
                "An unsigned update script is not run on any device", Plural(input.ScriptsToSign, "script"), "Review and sign", "sign"));
        }

        foreach (var c in input.Causes.Where(c => c.Measured && c.Devices > 0))
        {
            if (c.Key == "disconnected")
            {
                candidates.Add(Open("cause:disconnected", "blocked", "patching", $"Wait for {Plural(c.Devices, "device")} to check in",
                    "Off, asleep or off the network", Plural(c.Devices, "device"), "Queue Patch now", "queue") with { Status = "blocked" });
            }
            else if (c.Key.StartsWith("failure:", StringComparison.Ordinal))
            {
                candidates.Add(Open("cause:" + c.Key, "next", "patching", $"Fix: {c.Title} on {Plural(c.Devices, "device")}",
                    c.Explanation ?? c.Title, Plural(c.Devices, "device"), "Open failed updates", "repair"));
            }
            else if (c.Key == "restart")
            {
                candidates.Add(Open("cause:restart", "next", "patching", $"Restart {Plural(c.Devices, "device")}",
                    "Updated, waiting for a restart", Plural(c.Devices, "device"), "Open Autonomy", "autonomy"));
            }
        }

        var byKey = states.ToDictionary(s => s.Key, StringComparer.Ordinal);
        var today = Day(now);
        var result = new List<RemediationTaskDto>();

        foreach (var c in candidates)
        {
            if (!byKey.Remove(c.Key, out var s))
            {
                result.Add(c);
            }
            else if (s.Status == RemediationTaskStatus.Done && s.DoneUtc is { } d && Day(d) == today)
            {
                result.Add(c with { Group = "done", Status = "done", Owner = s.Owner, StartedUtc = s.StartedUtc, DoneUtc = s.DoneUtc });
            }
            else if (s.Status == RemediationTaskStatus.Done)
            {
                // Done on an earlier day and the problem is still here: it comes back, and says so.
                result.Add(c with { Reopened = true, Owner = s.Owner });
            }
            else
            {
                result.Add(c with { Status = "inProgress", Owner = s.Owner, StartedUtc = s.StartedUtc });
            }
        }

        // Done today and the problem has gone, so nothing produces the task any more: keep it, as done.
        foreach (var s in byKey.Values.Where(s => s.Status == RemediationTaskStatus.Done && s.DoneUtc is { } d && Day(d) == today))
        {
            result.Add(new RemediationTaskDto(s.Key, "done", s.Kind, s.Title, "", "", "", "", "done", s.Owner, s.StartedUtc, s.DoneUtc, false));
        }

        return result.Select(Finish).ToList();
    }

    /// <summary>
    /// Who has to act. A signed fix that devices have not run yet, devices that are off, and a restart that is waiting
    /// all clear by themselves; everything else needs somebody to sign, name an owner, contact a vendor or confirm.
    /// </summary>
    private static RemediationTaskDto Finish(RemediationTaskDto t) => t with
    {
        Needs = t.Status == "done" ? "done"
            : t.FixKind is "queue" or "autonomy" || (t.FixKind == "patch" && t.Status == "waiting") ? "automatic"
            : "person",
        ClosedByCheck = t.Status == "done" && t.Owner == CheckOwner,
    };

    private static RemediationTaskDto Open(string key, string group, string kind, string title, string why, string affects, string fix, string fixKind) =>
        new(key, group, kind, title, why, affects, fix, fixKind, "open", null, null, null, false);

    private static string Plural(int n, string noun) => $"{n} {noun}{(n == 1 ? "" : "s")}";
}
