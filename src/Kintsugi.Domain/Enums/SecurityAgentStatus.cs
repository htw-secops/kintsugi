namespace Kintsugi.Domain.Enums;

/// <summary>
/// What a host's agent found when it looked for one security agent (CrowdStrike Falcon, ...).
/// Stored by name, so a value can be added but never renamed. On the wire these are the lower-case words
/// <c>ok</c>, <c>stopped</c>, <c>missing</c>, <c>degraded</c> and <c>unknown</c>.
/// </summary>
public enum SecurityAgentStatus
{
    Ok,
    Stopped,

    /// <summary>Only reported when every detection method agrees it is not installed.</summary>
    Missing,
    Degraded,

    /// <summary>The agent could not tell (access denied, timeout, unsupported platform). Never read as missing.</summary>
    Unknown,
}
