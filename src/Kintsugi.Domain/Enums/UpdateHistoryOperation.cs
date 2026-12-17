namespace Kintsugi.Domain.Enums;

/// <summary>What Windows did with an update in one history entry. Stored by name; the agent sends <c>INSTALL</c> or <c>UNINSTALL</c>.</summary>
public enum UpdateHistoryOperation
{
    Install,
    Uninstall,
}
