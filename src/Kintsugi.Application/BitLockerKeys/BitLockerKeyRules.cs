using System.Text.RegularExpressions;

namespace Kintsugi.Application.BitLockerKeys;

/// <summary>
/// The shapes a BitLocker escrow request must have, checked at the boundary (IP-1158). Each pattern is repeated by hand in
/// the Windows agent's <c>bitlocker_keys.rs</c> (<c>is_protector_id</c>, <c>is_recovery_password</c>, <c>is_mount_point</c>),
/// which drops a line that fails it before sending, so the server never has to refuse a request that also carried good keys.
/// </summary>
public static partial class BitLockerKeyRules
{
    /// <summary>A GUID in braces, as <c>Win32_EncryptableVolume.GetKeyProtectors</c> writes a protector ID.</summary>
    public const string ProtectorIdPattern = @"^\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}$";

    /// <summary>Exactly 8 groups of 6 digits, the 48-digit password <c>manage-bde -protectors -get</c> shows.
    /// <c>[0-9]</c>, not <c>\d</c>, which in .NET also matches every other script's digits.</summary>
    public const string RecoveryPasswordPattern = @"^[0-9]{6}(-[0-9]{6}){7}$";

    /// <summary>A drive letter and a colon, <c>Win32_EncryptableVolume.DriveLetter</c>.</summary>
    public const string MountPointPattern = "^[A-Za-z]:$";

    /// <summary>Far more than a real volume carries. Stays above the agent's <c>MAX_PROTECTORS</c> (16), which cuts first.</summary>
    public const int MaxProtectors = 32;

    /// <summary>A reveal's reason: long enough to say which ticket or which call, short enough to stay a reason.</summary>
    public const int MinReasonLength = 5;

    [GeneratedRegex(ProtectorIdPattern)]
    private static partial Regex ProtectorIdRegex();

    [GeneratedRegex(RecoveryPasswordPattern)]
    private static partial Regex RecoveryPasswordRegex();

    [GeneratedRegex(MountPointPattern)]
    private static partial Regex MountPointRegex();

    public static bool IsProtectorId(string? value) => value is not null && ProtectorIdRegex().IsMatch(value);

    public static bool IsRecoveryPassword(string? value) => value is not null && RecoveryPasswordRegex().IsMatch(value);

    public static bool IsMountPoint(string? value) => value is not null && MountPointRegex().IsMatch(value);

    /// <summary>How a protector ID is stored and compared: upper case, braces kept.</summary>
    public static string Normalise(string protectorId) => protectorId.ToUpperInvariant();
}
