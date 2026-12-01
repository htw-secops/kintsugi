using System.Text.Json.Serialization;

namespace Kintsugi.Application.AssetRegister;

/// <summary>
/// The asset register's feed, as it arrives (IP-1011). The names are the register's own snake_case ones, pinned per
/// property so a change to this server's JSON defaults cannot rename them. Every field is optional on purpose: the
/// pull decides what a missing one means (<c>PullAssetRegisterCommandHandler</c>), rather than the parser failing.
/// </summary>
/// <remarks>Mirrors the register's documented contract by hand; nothing checks the two agree, so a field renamed on the
/// register's side arrives here as null and the host page goes quiet rather than wrong.</remarks>
public sealed record AssetRegisterResponse(
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("generated_at")] string? GeneratedAt,
    [property: JsonPropertyName("devices")] IReadOnlyList<RegisterDevice?>? Devices)
{
    public const string StatusOk = "ok";
    public const string StatusDisabled = "disabled";
}

public sealed record RegisterDevice(
    [property: JsonPropertyName("serial")] string? Serial,
    [property: JsonPropertyName("asset_tag")] string? AssetTag,
    [property: JsonPropertyName("snipe_url")] string? AssetUrl,
    [property: JsonPropertyName("register_url")] string? RegisterUrl,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("status_since")] string? StatusSince,
    [property: JsonPropertyName("holder")] RegisterHolder? Holder,
    [property: JsonPropertyName("site")] string? Site,
    [property: JsonPropertyName("office")] string? Office,
    [property: JsonPropertyName("office_leader")] string? OfficeLeader,
    [property: JsonPropertyName("device_type")] string? DeviceType,
    [property: JsonPropertyName("refresh_due")] string? RefreshDue,
    [property: JsonPropertyName("warranty_end")] string? WarrantyEnd,
    [property: JsonPropertyName("checks")] IReadOnlyList<RegisterCheck?>? Checks,
    [property: JsonPropertyName("workflows")] IReadOnlyList<RegisterWorkflow?>? Workflows);

/// <summary>Who holds a device. Null on the device means nobody does — a fact, which clears the host's person.</summary>
public sealed record RegisterHolder(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("email")] string? Email);

public sealed record RegisterCheck(
    [property: JsonPropertyName("key")] string? Key,
    [property: JsonPropertyName("label")] string? Label,
    [property: JsonPropertyName("tag")] string? Tag);

public sealed record RegisterWorkflow(
    [property: JsonPropertyName("kind")] string? Kind,
    [property: JsonPropertyName("state")] string? State,
    [property: JsonPropertyName("since")] string? Since,
    [property: JsonPropertyName("url")] string? Url);
