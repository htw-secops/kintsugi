using System.Text.Json.Serialization;

namespace Kintsugi.Domain.Enums;

/// <summary>
/// What a department's hosts get from the restart policy instead of the standard one. A host in no rule gets the standard
/// policy: reminders, then a final warning and a forced restart at the deadline.
/// </summary>
/// <remarks>
/// Stored and sent by name, so a value can be added but never renamed.
/// </remarks>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RestartTreatment
{
    /// <summary>Restarted like everyone else, but told early and exactly when: the reminders and a heads-up name the date
    /// and time of the restart, so people who deploy software or run long jobs can plan around it. The rule may also give
    /// them a longer deadline.</summary>
    AdvanceNotice,

    /// <summary>No prompts and no restarts from the policy: meeting-room devices and anything else an administrator names.</summary>
    Exempt,
}
