namespace Kintsugi.Application.AssetRegister;

/// <summary>
/// The asset register settings as the settings page sees them, with how the last pull went. Every field is returned:
/// nothing here is a credential (see <c>AssetRegisterSettings</c>). Mirrored by hand in the admin UI's
/// <c>web/lib/data/models/</c>.
/// </summary>
/// <param name="EndpointUrl">The register's feed. The pull's ID token is minted with exactly this string as its audience.</param>
/// <param name="HealthAudience">The audience a host-health caller's token must carry. Null refuses everyone.</param>
/// <param name="HealthCallers">Caller emails allowed to read host health. Empty refuses everyone.</param>
/// <param name="HorizonCallers">Caller emails allowed to read the Horizon compliance feed. A list of its own, so a host-health
/// caller is not one by being on the other. Empty refuses everyone.</param>
/// <param name="KevCallers">Caller emails allowed to read the known-exploited findings feed. A list of its own, the same way.
/// Empty refuses everyone.</param>
/// <param name="RemovalCallers">Caller emails allowed to ask for a host's removal by serial (IP-1257). A list of its own;
/// each one can make Kintsugi uninstall its agent from an end-user device. Empty refuses everyone.</param>
/// <param name="HeldCount">How many asset records this server holds now.</param>
public record AssetRegisterSettingsDto(
    bool Enabled,
    string? EndpointUrl,
    string? HealthAudience,
    IReadOnlyList<string> HealthCallers,
    IReadOnlyList<string> HorizonCallers,
    IReadOnlyList<string> KevCallers,
    IReadOnlyList<string> RemovalCallers,
    DateTimeOffset? LastPullUtc,
    string? LastPullStatus,
    int? LastPullCount,
    string? LastError,
    int HeldCount);

/// <summary>How one pull went: <c>ok</c>, <c>disabled</c> or <c>error</c>, the records held afterwards, and why it failed.</summary>
public record AssetRegisterPullResult(string Status, int Count, string? Error);
