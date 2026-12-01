using System.Text.Json;
using Kintsugi.Domain.Common;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>One device as the asset register last described it, keyed by serial number (IP-1011). Written only by
/// <c>PullAssetRegisterCommandHandler</c>; read by the Hosts list and the host page.</summary>
/// <remarks>
/// <para>
/// The register is the authority for everything here, and this server shows it rather than judging it: in particular
/// <see cref="Checks"/> are the register's own open items, worked out once on its side, and nothing in this server
/// recomputes them — two systems working out "wrong holder" separately would end up disagreeing.
/// </para>
/// <para>
/// <strong>No person is kept on this row.</strong> The holder is written into the matching host's assigned person,
/// where it is fenced behind a recorded Reveal like any other; a device no host matches has no use for one. The office
/// leader is kept only as a short name (<c>AssignedPerson.ShortName</c>), for the same reason.
/// </para>
/// <para>
/// Every link is an absolute https URL or nothing: <c>PullAssetRegisterCommandHandler</c> drops anything else before
/// it reaches this row, because the admin UI opens them.
/// </para>
/// </remarks>
public class AssetRecord : BaseEntity
{
    public const int MaxSerialLength = 100;
    public const int MaxTextLength = 200;
    public const int MaxUrlLength = 1000;

    /// <summary>Open checks or workflows kept per device. A real device has one or two; the cap bounds the column.</summary>
    public const int MaxItems = 20;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Upper-cased and trimmed, the way both sides key a device (<see cref="NormalizeSerial"/>).</summary>
    public string SerialNumber { get; private set; } = default!;

    public string? AssetTag { get; private set; }
    public string? Status { get; private set; }
    public DateOnly? StatusSince { get; private set; }
    public string? Site { get; private set; }
    public string? Office { get; private set; }
    public string? OfficeLeaderShortName { get; private set; }
    public string? DeviceType { get; private set; }
    public DateOnly? RefreshDue { get; private set; }
    public DateOnly? WarrantyEnd { get; private set; }

    /// <summary>The device's record in the asset system the register reads (a link the register supplies).</summary>
    public string? AssetUrl { get; private set; }

    /// <summary>The device's page in the register itself.</summary>
    public string? RegisterUrl { get; private set; }

    public string ChecksJson { get; private set; } = "[]";
    public string WorkflowsJson { get; private set; } = "[]";

    /// <summary>When this server last received this device in a pull it kept.</summary>
    public DateTimeOffset ReceivedAtUtc { get; private set; }

    public IReadOnlyList<AssetCheck> Checks => JsonSerializer.Deserialize<List<AssetCheck>>(ChecksJson, Json) ?? [];

    public IReadOnlyList<AssetWorkflow> Workflows => JsonSerializer.Deserialize<List<AssetWorkflow>>(WorkflowsJson, Json) ?? [];

    private AssetRecord()
    {
    }

    public static AssetRecord Create(string serialNumber, AssetFacts facts, DateTimeOffset receivedAt)
    {
        var serial = NormalizeSerial(serialNumber);
        if (serial.Length == 0 || serial.Length > MaxSerialLength)
        {
            throw new DomainException($"A serial number is 1 to {MaxSerialLength} characters.");
        }

        var record = new AssetRecord { SerialNumber = serial };
        record.Replace(facts, receivedAt);
        return record;
    }

    public void Replace(AssetFacts facts, DateTimeOffset receivedAt)
    {
        AssetTag = Cut(facts.AssetTag);
        Status = Cut(facts.Status);
        StatusSince = facts.StatusSince;
        Site = Cut(facts.Site);
        Office = Cut(facts.Office);
        OfficeLeaderShortName = Cut(facts.OfficeLeaderShortName);
        DeviceType = Cut(facts.DeviceType);
        RefreshDue = facts.RefreshDue;
        WarrantyEnd = facts.WarrantyEnd;
        AssetUrl = Link(facts.AssetUrl);
        RegisterUrl = Link(facts.RegisterUrl);
        ChecksJson = JsonSerializer.Serialize(
            (facts.Checks ?? []).Take(MaxItems).Select(c => new AssetCheck(Cut(c.Key) ?? "", Cut(c.Label) ?? "", Cut(c.Tag) ?? "")), Json);
        WorkflowsJson = JsonSerializer.Serialize(
            (facts.Workflows ?? []).Take(MaxItems).Select(w => new AssetWorkflow(Cut(w.Kind) ?? "", Cut(w.State) ?? "", w.Since, Link(w.Url))), Json);
        ReceivedAtUtc = receivedAt;
        MarkUpdated();
    }

    public static string NormalizeSerial(string serialNumber) => serialNumber.Trim().ToUpperInvariant();

    /// <summary>An absolute https URL with no user info, or null. The admin UI opens these, so a <c>javascript:</c>
    /// or plain-http link from a misbehaving register never reaches it.</summary>
    public static string? Link(string? value)
    {
        var text = value?.Trim();
        return text is { Length: > 0 and <= MaxUrlLength } && OutlookSignatureSourceSettings.IsHttpsUrl(text) ? text : null;
    }

    /// <summary>Trimmed, NUL-free (Postgres cannot store U+0000 in text) and cut to <see cref="MaxTextLength"/>; blank is null.</summary>
    public static string? Cut(string? value)
    {
        var text = value?.Replace("\0", string.Empty).Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        if (text.Length <= MaxTextLength)
        {
            return text;
        }

        var length = char.IsHighSurrogate(text[MaxTextLength - 1]) ? MaxTextLength - 1 : MaxTextLength;
        return text[..length];
    }
}

/// <summary>One open item the register raised against a device, shown as it was sent.</summary>
public sealed record AssetCheck(string Key, string Label, string Tag);

/// <summary>One open workflow on a device: status only, never a message or its history.</summary>
public sealed record AssetWorkflow(string Kind, string State, DateOnly? Since, string? Url);

/// <summary>What a pull says about one device, already parsed; <see cref="AssetRecord"/> trims and caps it.</summary>
public sealed record AssetFacts(
    string? AssetTag,
    string? Status,
    DateOnly? StatusSince,
    string? Site,
    string? Office,
    string? OfficeLeaderShortName,
    string? DeviceType,
    DateOnly? RefreshDue,
    DateOnly? WarrantyEnd,
    string? AssetUrl,
    string? RegisterUrl,
    IReadOnlyList<AssetCheck>? Checks,
    IReadOnlyList<AssetWorkflow>? Workflows);
