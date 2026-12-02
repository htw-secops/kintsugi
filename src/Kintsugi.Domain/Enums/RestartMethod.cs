using System.Text.Json.Serialization;

namespace Kintsugi.Domain.Enums;

/// <summary>How a restart cycle on a Windows host ended. Stored and sent by name, so a value can be added but never renamed.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RestartMethod
{
    /// <summary>Silently, in quiet hours, by the agent.</summary>
    Quiet,

    /// <summary>The person restarted after a prompt.</summary>
    User,

    /// <summary>The person shut the device down.</summary>
    Shutdown,

    /// <summary>By the agent at the deadline.</summary>
    Forced,
}
