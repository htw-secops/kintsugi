using Kintsugi.Domain.Enums;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// Whether a server may patch now (IP-1130): the one place the rule is written. The check-in handler asks it on every check-in
/// from a server and sends the answer as <c>serverPatching.patchNow</c>; the agents act on it (IP-1131) and never work
/// it out themselves, so the window, its zone and the Do now flag stay in C#.
/// </summary>
public static class ServerPatchDecision
{
    /// <summary>
    /// <c>!inMaintenance &amp;&amp; (Anytime || (Window &amp;&amp; now is inside the window) || Do now pending)</c>.
    /// A Window mode with no window saved is never inside it, so only Do now opens it.
    /// </summary>
    public static bool PatchNow(
        ServerPatchMode mode, ServerPatchWindow? window, bool doNowPending, bool inMaintenance, DateTimeOffset now) =>
        !inMaintenance
        && (mode == ServerPatchMode.Anytime
            || (mode == ServerPatchMode.Window && window is not null && window.Contains(now))
            || doNowPending);

    /// <summary>The same decision for a host as it is stored.</summary>
    public static bool PatchNow(Host host, DateTimeOffset now) =>
        PatchNow(host.PatchMode, host.PatchWindow, host.PatchRunPending, host.IsInMaintenance(now), now);
}
