namespace Kintsugi.Domain.Enums;

/// <summary>
/// Which hosts the local-administrator rotation (IP-1272) runs on. An ordinal on the wire, like most enums here
/// (<c>web/CLAUDE.md</c>, "Enums cross the wire"): members are appended, never reordered, and
/// <c>web/lib/domain/entities/enums.dart</c> mirrors this order.
/// </summary>
public enum LapsMode
{
    /// <summary>Nothing rotates. What applies until an administrator turns it on.</summary>
    Off,

    /// <summary>Only the hosts in <c>LapsSettings.PilotHostIds</c>.</summary>
    Pilot,

    /// <summary>Every host the agent finds eligible (workstations).</summary>
    All,
}

/// <summary>Where a stored local-administrator password stands. Stored by name.</summary>
public enum LocalAdminPasswordStatus
{
    /// <summary>The agent escrowed it before setting it on the device and has not yet reported that it did. It may
    /// already be the live password if the agent crashed in between, so it is kept and revealable.</summary>
    Pending,

    /// <summary>The password the agent last reported setting, and the server confirmed.</summary>
    Current,

    /// <summary>The generation before <see cref="Current"/>.</summary>
    Previous,
}
