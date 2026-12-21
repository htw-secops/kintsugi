using System.Text.Json.Serialization;
using Kintsugi.Application.Hosts;
using Kintsugi.Application.PatchFailures;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using MediatR;

namespace Kintsugi.Application.Horizon.Queries.GetHorizonFleet;

public sealed record GetHorizonFleetQuery : IRequest<HorizonFleet>;

// Only aggregate numbers leave Kintsugi. A missing or expired asset register cannot certify zero matches.
public sealed record HorizonFleet(
    [property: JsonPropertyName("basis")] string Basis,
    [property: JsonPropertyName("generated_at")] DateTimeOffset GeneratedAt,
    [property: JsonPropertyName("managed_devices")] int ManagedDevices,
    [property: JsonPropertyName("unidentified_hosts")] int UnidentifiedHosts,
    [property: JsonPropertyName("duplicate_hosts")] int DuplicateHosts,
    [property: JsonPropertyName("recent_devices")] int RecentDevices,
    [property: JsonPropertyName("servers")] int Servers,
    [property: JsonPropertyName("platforms")] IReadOnlyDictionary<string, int> Platforms,
    [property: JsonPropertyName("windows")] WindowsSummary Windows,
    [property: JsonPropertyName("failures")] FailureSummary Failures,
    [property: JsonPropertyName("register")] RegisterSummary? Register);

public sealed record WindowsSummary(
    [property: JsonPropertyName("devices")] int Devices,
    [property: JsonPropertyName("recent")] int Recent,
    [property: JsonPropertyName("verdicts")] IReadOnlyDictionary<string, int> Verdicts,
    [property: JsonPropertyName("baseline_utc")] DateTimeOffset? BaselineUtc);

public sealed record FailureSummary(
    [property: JsonPropertyName("devices")] int Devices,
    [property: JsonPropertyName("by_platform")] IReadOnlyDictionary<string, int> ByPlatform,
    [property: JsonPropertyName("os_failures")] int OsFailures,
    [property: JsonPropertyName("software_failures")] int SoftwareFailures,
    [property: JsonPropertyName("os_devices")] int OsDevices,
    [property: JsonPropertyName("repairing")] int Repairing);

public sealed record RegisterSummary(
    [property: JsonPropertyName("received_at")] DateTimeOffset ReceivedAt,
    [property: JsonPropertyName("records")] int Records,
    [property: JsonPropertyName("matched")] int Matched,
    [property: JsonPropertyName("unmatched")] int Unmatched,
    [property: JsonPropertyName("in_use_without_agent")] int InUseWithoutAgent,
    [property: JsonPropertyName("recent_unmatched")] int RecentUnmatched,
    [property: JsonPropertyName("by_status")] IReadOnlyDictionary<string, int> ByStatus);

public sealed record FleetHost(Guid Id, string Serial, HostRole Role, string? Os, string? OsId,
    string? Version, DateTimeOffset? Seen, bool Restart, int? Updates, DateTimeOffset? Scanned);
public sealed record FleetFailure(Guid HostId, string Application, string Details, DateTimeOffset First, DateTimeOffset Last);
public sealed record FleetAsset(string Serial, string? Status, DateTimeOffset Received);
public sealed record FleetInventory(IReadOnlyList<FleetHost> Hosts, IReadOnlyList<FleetFailure> Failures,
    IReadOnlyList<WindowsPatchBaseline> Baselines, IReadOnlyList<FleetAsset> Assets,
    DateTimeOffset? RegisterPulled, int? RegisterCount);

public interface IHorizonFleetReader
{
    Task<FleetInventory> ReadAsync(CancellationToken cancellationToken);
}

public sealed class GetHorizonFleetQueryHandler(IHorizonFleetReader reader, TimeProvider time)
    : IRequestHandler<GetHorizonFleetQuery, HorizonFleet>
{
    public async Task<HorizonFleet> Handle(GetHorizonFleetQuery request, CancellationToken cancellationToken)
    {
        var inventory = await reader.ReadAsync(cancellationToken);
        var now = time.GetUtcNow();
        bool Recent(FleetHost host) => host.Seen is { } at && at <= now &&
            now - at < TimeSpan.FromDays(WindowsPatchCompliance.StaleDays);
        static string Platform(FleetHost host) => !string.IsNullOrWhiteSpace(host.OsId)
            ? PlatformBucket.Linux : PlatformBucket.From(host.Os);
        static Dictionary<string, int> Counts(IEnumerable<string> values) =>
            values.GroupBy(value => value).ToDictionary(g => g.Key, g => g.Count());

        var identified = inventory.Hosts.Where(h => !string.IsNullOrWhiteSpace(h.Serial)).ToList();
        var devices = identified.GroupBy(h => AssetRecord.NormalizeSerial(h.Serial))
            .ToDictionary(group => group.Key, group => group.OrderByDescending(h => h.Seen).ThenBy(h => h.Id).First());
        var windows = devices.Values.Where(h =>
            h.Role == HostRole.EndUserDevice && Platform(h) == PlatformBucket.Windows).ToList();
        var baselines = inventory.Baselines.Where(b => b.EffectiveFromUtc <= now).ToArray();
        var verdicts = windows.Select(h => h.Seen > now ? WindowsPatchCompliance.Unknown :
            WindowsPatchCompliance.Of(h.Os, h.Version, h.Seen, baselines, now, h.Restart, h.Updates, h.Scanned)?.State
                ?? WindowsPatchCompliance.Unknown);
        var compliance = new WindowsSummary(windows.Count, windows.Count(Recent), Counts(verdicts),
            baselines.Max(b => (DateTimeOffset?)b.EffectiveFromUtc));

        // A retry increments FailureCount on the same outstanding issue. A device can have
        // several issues, even on an older registration with the same serial.
        var byId = identified.ToDictionary(h => h.Id, h => AssetRecord.NormalizeSerial(h.Serial));
        var failures = inventory.Failures.Where(f => byId.ContainsKey(f.HostId)).ToList();
        var failed = failures.Select(f => byId[f.HostId]).Distinct().ToList();
        var os = failures.Where(f => OperatingSystemUpdateFailure.IsOperatingSystem(f.Application)).ToList();
        var failureSummary = new FailureSummary(failed.Count, Counts(failed.Select(key => Platform(devices[key]))),
            os.Count, failures.Count - os.Count, os.Select(f => byId[f.HostId]).Distinct().Count(),
            // A single old failure may still be outstanding after its automatic repair window ended.
            os.Count(f => f.First <= f.Last && f.Last <= now &&
                OperatingSystemUpdateFailure.IsKintsugiRepairing(f.Application, f.Details, f.First, now)));

        RegisterSummary? register = null;
        if (FleetRegister.Current(inventory.RegisterPulled, inventory.RegisterCount, inventory.Assets, now) is { } records)
        {
            var matched = devices.Keys.Where(records.ContainsKey).ToList();
            register = new RegisterSummary(inventory.Assets.Min(a => a.Received), records.Count,
                matched.Count, devices.Count - matched.Count,
                records.Count(r => r.Value == "in_use" && !devices.ContainsKey(r.Key)),
                devices.Count(p => Recent(p.Value) && !records.ContainsKey(p.Key)),
                Counts(matched.Select(serial => records[serial])));
        }

        return new HorizonFleet("kintsugi-fleet-v1", now, devices.Count, inventory.Hosts.Count - identified.Count,
            identified.Count - devices.Count, devices.Values.Count(Recent),
            devices.Values.Count(h => h.Role == HostRole.Server), Counts(devices.Values.Select(Platform)),
            compliance, failureSummary, register);
    }
}

/// <summary>Use the same verified population for aggregate reporting and the admin review.</summary>
internal static class FleetRegister
{
    internal static Dictionary<string, string>? Current(DateTimeOffset? pulled, int? count,
        IReadOnlyList<FleetAsset> assets, DateTimeOffset now)
    {
        if (pulled == null || !Fresh(pulled.Value, now) || assets.Count == 0 || count != assets.Count) return null;
        var records = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var asset in assets)
            if (string.IsNullOrWhiteSpace(asset.Serial) || !Fresh(asset.Received, now) ||
                !records.TryAdd(AssetRecord.NormalizeSerial(asset.Serial), Status(asset.Status))) return null;
        return records;
    }

    private static bool Fresh(DateTimeOffset stamp, DateTimeOffset now) =>
        stamp <= now && now - stamp < TimeSpan.FromDays(1);

    // Register status text is externally supplied. Only return the defined categories.
    private static string Status(string? value) => value?.Split(" - ", 2)[0].Trim().ToLowerInvariant() switch
    {
        "in use" => "in_use",
        "in stock" => "in_stock",
        "in transit" => "in_transit",
        "in maintenance" => "maintenance",
        "missing" => "missing",
        "retired" => "retired",
        null or "" => "unknown",
        _ => "other"
    };
}
