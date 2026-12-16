using Kintsugi.Application.SnipeIt;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

/// <summary>The one <see cref="SnipeItSettings"/> row, if an administrator has saved it (or migration
/// <c>AddSnipeItSettings</c> carried the warranty lookup's connection over).</summary>
public interface ISnipeItSettingsRepository
{
    Task<SnipeItSettings?> GetAsync(CancellationToken cancellationToken);

    Task AddAsync(SnipeItSettings settings, CancellationToken cancellationToken);
}

/// <summary>Where Snipe-IT is and the token to present there.</summary>
public sealed record SnipeItConnection(string BaseUrl, string Token)
{
    public static SnipeItConnection? From(SnipeItSettings? settings) =>
        settings is { IsConnected: true } ? new SnipeItConnection(settings.Url!, settings.Token!) : null;

    // The token must never reach a log line or an error message through a record's generated ToString.
    public override string ToString() => $"SnipeItConnection {{ BaseUrl = {BaseUrl} }}";
}

/// <summary>
/// Snipe-IT's REST API (<c>/api/v1</c>), implemented by <c>SnipeItClient</c>. Every string it returns has been
/// html-unescaped (Snipe's API returns <c>&amp;#039;</c> for an apostrophe), and every failure is an
/// <see cref="Exceptions.ExternalServiceException"/> whose message carries a status code or Snipe's own words, never the
/// token. Requests are paced to about 85 a minute, shared by every caller in the process; a 429 is waited out.
/// </summary>
public interface ISnipeItClient
{
    /// <summary>Every asset, paged, and checked against Snipe's reported total: a short read throws rather than
    /// returning a partial list, which would look like assets that do not exist.</summary>
    Task<IReadOnlyList<SnipeItAsset>> ListAssetsAsync(SnipeItConnection connection, CancellationToken cancellationToken);

    /// <summary>Every archived asset (<c>hardware?status=Archived</c>). <see cref="ListAssetsAsync"/> never returns them: Snipe's
/// default list leaves archived assets out, so a PC marked Retired - Disposed is only found here. Read for the status report
/// alone, never merged into the sync's own list: a serial on both an archived and a live asset would read as ambiguous.</summary>
    Task<IReadOnlyList<SnipeItAsset>> ListArchivedAssetsAsync(SnipeItConnection connection, CancellationToken cancellationToken);

    /// <summary>Every row of a simple list (models, manufacturers, status labels, categories, fieldsets), whole.</summary>
    Task<IReadOnlyList<SnipeItItem>> ListAsync(SnipeItConnection connection, SnipeItList list, CancellationToken cancellationToken);

    /// <summary>Every custom field, with its <c>db_column_name</c>.</summary>
    Task<IReadOnlyList<SnipeItField>> ListFieldsAsync(SnipeItConnection connection, CancellationToken cancellationToken);

    Task<SnipeItAsset> GetAssetAsync(SnipeItConnection connection, int id, CancellationToken cancellationToken);

    /// <summary>PATCHes the named columns of one asset. Retried on a 429 only.</summary>
    Task UpdateAssetAsync(SnipeItConnection connection, int id, IReadOnlyDictionary<string, object> values, CancellationToken cancellationToken);

    /// <summary>Creates an asset and returns its id. Retried on a 429 only.</summary>
    Task<int> CreateAssetAsync(SnipeItConnection connection, IReadOnlyDictionary<string, object> values, CancellationToken cancellationToken);

    Task<int> CreateManufacturerAsync(SnipeItConnection connection, string name, CancellationToken cancellationToken);

    /// <summary>Creates a model. <paramref name="modelNumber"/> is sent only when given: a monitor's model carries the
    /// monitor's friendly name there, as the NinjaOne script set it (IP-1137).</summary>
    Task<int> CreateModelAsync(
        SnipeItConnection connection, string name, int categoryId, int manufacturerId, int fieldsetId, CancellationToken cancellationToken,
        string? modelNumber = null);

    /// <summary>Checks an asset out to a location (<c>POST hardware/{id}/checkout</c>). Only the monitor half of the sync
    /// calls it (IP-1137): a PC's checkout belongs to people. Retried on a 429 only.</summary>
    Task CheckoutToLocationAsync(SnipeItConnection connection, int assetId, int locationId, CancellationToken cancellationToken);
}

public enum SnipeItList
{
    Models,
    Manufacturers,
    StatusLabels,
    Categories,
    Fieldsets,
    Locations,
}

/// <summary>One Snipe asset as the sync reads it. <see cref="CustomFields"/> is keyed by <c>db_column_name</c> (Snipe
/// keys its own JSON by the field's label, which an administrator can rename). <see cref="CategoryId"/> (the model's
/// category), <see cref="RtdLocationId"/> (the default location) and <see cref="AssignedTo"/> (what it is checked out
/// to, if anything) are read for the monitor half (IP-1137). <see cref="StatusName"/> and <see cref="StatusType"/> (Snipe's
/// <c>status_label</c> name, and its type: <c>deployable</c>, <c>pending</c>, <c>undeployable</c> or <c>archived</c>) are read so
/// the run can list the PCs Snipe says are finished with; nothing is written back to them.</summary>
public sealed record SnipeItAsset(
    int Id,
    string? Serial,
    string? Name,
    string? AssetTag,
    int? ModelId,
    string? ModelName,
    IReadOnlyDictionary<string, string?> CustomFields,
    int? CategoryId = null,
    int? RtdLocationId = null,
    SnipeItAssignment? AssignedTo = null,
    string? StatusName = null,
    string? StatusType = null);

/// <summary>What an asset is checked out to: Snipe's <c>assigned_to</c>, whose <see cref="Type"/> is <c>location</c>,
/// <c>user</c> or <c>asset</c>.</summary>
public sealed record SnipeItAssignment(string Type, int Id, string? Name);

public sealed record SnipeItItem(int Id, string Name);

public sealed record SnipeItField(int Id, string Name, string DbColumnName);

/// <summary>The narrow, Application-layer view of the background Snipe-IT sync, the shape
/// <see cref="IVantaSyncCoordinator"/> has: ask it to run, and read whether it is running.</summary>
public interface ISnipeItSyncCoordinator
{
    /// <summary>Asks for a run; false when one is already in flight (Sync now answers 409). Two runs at once would each
    /// read the whole list and then write over each other, and double the request rate Snipe sees.</summary>
    bool TryRequestStart();

    SnipeItSyncStatusDto GetStatus();
}
