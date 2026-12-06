using System.Text.Json.Serialization;

namespace Kintsugi.Domain.Enums;

/// <summary>
/// How far the restart policy is switched on across the fleet. Before this, each Windows host was switched on by hand, with
/// the two files `restart-prompts-enabled` and `restart-enforcement-enabled` in its state directory. A file still switches its
/// own host on (a pilot), so the policy applies where the file exists <b>or</b> the fleet's rollout says so.
/// </summary>
/// <remarks>
/// Stored and sent to the admin UI by name, so a value can be added but never renamed. The agent is sent the lower-case word
/// instead (<c>RestartPolicyResolver</c> writes it, <c>restart_config.rs</c> reads it), like the treatment.
/// </remarks>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RestartRollout
{
    /// <summary>Nothing shown and nothing restarted, except on a host switched on by its own file. The policy still runs in
    /// the agent as a dry run, logging what it would do.</summary>
    Off,

    /// <summary>The reminders, the final warning and the countdown are shown, and a person's "Restart now" is honoured, but the
    /// policy never restarts a host by itself.</summary>
    Prompts,

    /// <summary>The prompts, and the policy restarts the host itself: quietly when it is idle in quiet hours, and at the
    /// deadline after the warnings.</summary>
    Enforce,
}
