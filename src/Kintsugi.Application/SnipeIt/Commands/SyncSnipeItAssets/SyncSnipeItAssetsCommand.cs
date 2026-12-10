using System.Text.RegularExpressions;
using MediatR;
using Kintsugi.Application.Baselines;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Hosts;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.SnipeIt.Commands.SyncSnipeItAssets;

/// <summary>One Snipe-IT PC asset sync run (IP-1136): hourly from <c>SnipeItSyncBackgroundService</c>, or "Sync now".
/// Returns the report it stored on <see cref="SnipeItSettings.LastRunJson"/>.</summary>
public record SyncSnipeItAssetsCommand : IRequest<SnipeItRunReport>;

/// <summary>The sync's fixed numbers.</summary>
public static class SnipeItSync
{
    /// <summary>A run that would change more than this share of the matched assets stops before writing.</summary>
    public const int BreakerPercent = 10;

    public const int MaxPlanEntries = 500;
    public const int MaxListEntries = 500;

    /// <summary>A run gives up after this many failed writes in a row: something is wrong with Snipe or the token, and
    /// carrying on would only spend the request budget other Snipe clients share.</summary>
    public const int MaxConsecutiveFailures = 10;

    /// <summary>The script's <c>$invalidSerials</c>, matched as patterns as it did, plus its five-character minimum. A
    /// placeholder serial would match, or create, the wrong asset.</summary>
    public static readonly IReadOnlyList<string> InvalidSerials = ["To Be Filled By O.E.M.", "Default_String", "INVALID", "None", "0123456789"];

    /// <summary>
    /// Whether a run must stop before writing: it would change more than <see cref="BreakerPercent"/> of the matched
    /// assets, or create assets for more than that share of the hosts in scope, or create any at all while matching none.
    /// </summary>
    /// <remarks>Creates count because the worst failure looks like nothing matching: a wrong address, a token that cannot
    /// see the assets, or a serial format change would otherwise create a Snipe asset for every PC, and then do it again
    /// the next hour. A real bulk create still goes through with "Allow this run once".</remarks>
    public static bool Trips(int changed, int matched, int creating, int hosts) =>
        (matched > 0 && changed * 100 > matched * BreakerPercent)
        || (creating > 0 && (matched == 0 || creating * 100 > hosts * BreakerPercent));

    public static string Key(string? serial) => (serial ?? string.Empty).Trim().ToUpperInvariant();

    public static bool IsUsableSerial(string serial) =>
        serial.Trim().Length >= 5
        && !InvalidSerials.Any(p => Regex.IsMatch(serial, Regex.Escape(p), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
}

/// <summary>
/// Writes each Windows host's facts into its Snipe-IT asset, replacing NinjaOne's "Snipe bitbucket" script (IP-1134,
/// design A: agents report, only this server writes Snipe). See "Snipe-IT: the asset sync" in src/CLAUDE.md.
/// </summary>
/// <remarks>
/// <para><b>Read whole, then plan, then write.</b> Every asset, model and manufacturer is read first; a short or failed
/// read stops the run with nothing written, because a partial list would look like assets to create. The plan is built
/// in memory, the change breaker judges it, and only then does anything reach Snipe.</para>
/// <para><b>Only what differs is written, and never the asset tag, location, status or checkout of an existing
/// asset</b>: those belong to people and to the other Snipe writers (gwtools, snipe-automations). The payload is built
/// from three sources only: <c>name</c>, <c>model_id</c> and the mapped custom fields, whose columns
/// <see cref="SnipeItSettings"/> holds to <c>_snipeit_*</c>.</para>
/// <para><b>Unknown leaves Snipe alone.</b> A fact the inventory lacks is not written (<see cref="SnipeItFacts.ValueOf"/>),
/// so a part the agent failed to read never clears a field.</para>
/// </remarks>
public class SyncSnipeItAssetsCommandHandler : IRequestHandler<SyncSnipeItAssetsCommand, SnipeItRunReport>
{
    private readonly ISnipeItSettingsRepository _settings;
    private readonly IHostRepository _hosts;
    private readonly ISnipeItClient _snipe;
    private readonly IUnitOfWork _unitOfWork;

    public SyncSnipeItAssetsCommandHandler(ISnipeItSettingsRepository settings, IHostRepository hosts, ISnipeItClient snipe, IUnitOfWork unitOfWork)
    {
        _settings = settings;
        _hosts = hosts;
        _snipe = snipe;
        _unitOfWork = unitOfWork;
    }

    public async Task<SnipeItRunReport> Handle(SyncSnipeItAssetsCommand request, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var settings = await _settings.GetAsync(cancellationToken);
        if (settings is not { Enabled: true } || SnipeItConnection.From(settings) is not { } connection)
        {
            // Not recorded: a switched-off sync keeps the last real report on the page.
            return SnipeItRunReport.Failure(now, settings?.DryRun ?? true, "The Snipe-IT sync is switched off or has no connection.");
        }

        var dryRun = settings.DryRun;
        var allowOnce = settings.AllowNextRun;

        var hosts = (await _hosts.GetAllAsync(cancellationToken))
            .Where(h => !h.RemovalRequested && h.DeletedAtUtc is null && BaselineCompliance.IsWindows(h))
            .Select(h => (Host: h, Inventory: HardwareInventory.FromStored(h.HardwareInventoryJson)))
            .Where(x => x.Inventory is not null)
            .Select(x => (x.Host, Inventory: x.Inventory!))
            .OrderBy(x => x.Host.Hostname, StringComparer.OrdinalIgnoreCase)
            .ToList();

        IReadOnlyList<SnipeItAsset> assets;
        IReadOnlyList<SnipeItItem> models, manufacturers;
        try
        {
            assets = await _snipe.ListAssetsAsync(connection, cancellationToken);
            models = await _snipe.ListAsync(connection, SnipeItList.Models, cancellationToken);
            manufacturers = await _snipe.ListAsync(connection, SnipeItList.Manufacturers, cancellationToken);
        }
        catch (ExternalServiceException ex)
        {
            return await RecordAsync(settings,
                SnipeItRunReport.Failure(now, dryRun, $"Nothing was written: Snipe-IT could not be read whole. {ex.Message}", hosts.Count),
                cancellationToken);
        }

        var plan = Planner.Build(settings, hosts, assets, models, manufacturers);
        if (!dryRun)
        {
            // "Allow this run once" is spent by the next real run that gets as far as a plan, whatever that run turns out
            // to need. A run that could not read Snipe has not used it.
            settings.SpendAllowNextRun();
        }

        var changed = plan.Writes.Count(w => w.Asset is not null && w.CountsForBreaker);
        var creating = plan.Writes.Count(w => w.Asset is null);
        var tripped = SnipeItSync.Trips(changed, plan.Matched, creating, hosts.Count);
        var breaker = new SnipeItBreakerVerdict(changed, plan.Matched, SnipeItSync.BreakerPercent, tripped, tripped && allowOnce && !dryRun,
            creating, hosts.Count);

        var planned = plan.Writes.Take(SnipeItSync.MaxPlanEntries)
            .Select(w => new SnipeItPlannedAsset(w.Host.Hostname, w.Host.SerialNumber, w.Asset?.Id, w.Asset is null ? "create" : "update", w.Changes))
            .ToList();
        var creates = plan.Writes.Count(w => w.Asset is null);
        var updates = plan.Writes.Count - creates;
        var unchanged = plan.Matched - updates;
        var skipped = plan.Skipped.Take(SnipeItSync.MaxListEntries).ToList();
        var warnings = plan.Warnings.Take(SnipeItSync.MaxListEntries).ToList();
        var truncated = plan.Writes.Count > SnipeItSync.MaxPlanEntries;

        if (dryRun || (tripped && !allowOnce))
        {
            var error = dryRun
                ? null
                : $"Nothing was written: this run would change {changed} of {plan.Matched} matched assets and create {creating} of "
                  + $"{hosts.Count} PCs' assets, past the change breaker ({SnipeItSync.BreakerPercent}% of either, or any create when "
                  + "nothing matched). Check the plan, then use \"Allow this run once\" if the change is meant.";
            return await RecordAsync(settings,
                new SnipeItRunReport(now, dryRun, !tripped || dryRun, error, hosts.Count, plan.Matched, creates, updates, unchanged, 0,
                    breaker, skipped, [], warnings, planned, truncated),
                cancellationToken);
        }

        var failures = new List<string>();
        int created = 0, updated = 0, failed = 0, inARow = 0;
        var newModels = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var newManufacturers = plan.ManufacturerIds.ToDictionary(StringComparer.OrdinalIgnoreCase);
        foreach (var write in plan.Writes)
        {
            try
            {
                var values = new Dictionary<string, object>(write.Values, StringComparer.Ordinal);
                if (write.NewModel is { } model)
                {
                    values["model_id"] = await EnsureModelAsync(connection, model, newModels, newManufacturers, cancellationToken);
                }

                int id;
                if (write.Asset is { } asset)
                {
                    id = asset.Id;
                    await _snipe.UpdateAssetAsync(connection, id, values, cancellationToken);
                }
                else
                {
                    id = await _snipe.CreateAssetAsync(connection, values, cancellationToken);
                }

                var readBack = await _snipe.GetAssetAsync(connection, id, cancellationToken);
                var mismatches = Mismatches(values, readBack);
                if (mismatches.Count > 0)
                {
                    failed++;
                    Add(failures, $"{write.Host.Hostname}: asset {id} did not keep what was written ({string.Join("; ", mismatches)}).");
                }
                else if (write.Asset is null)
                {
                    created++;
                }
                else
                {
                    updated++;
                }

                inARow = 0;
            }
            catch (ExternalServiceException ex)
            {
                failed++;
                Add(failures, $"{write.Host.Hostname}: {ex.Message}");
                if (++inARow >= SnipeItSync.MaxConsecutiveFailures)
                {
                    Add(failures, $"Stopped after {SnipeItSync.MaxConsecutiveFailures} failed writes in a row; the rest were not tried.");
                    break;
                }
            }
        }

        return await RecordAsync(settings,
            new SnipeItRunReport(now, false, true, null, hosts.Count, plan.Matched, created, updated, unchanged, failed,
                breaker, skipped, failures, warnings, planned, truncated),
            cancellationToken);
    }

    private async Task<int> EnsureModelAsync(
        SnipeItConnection connection, NewModel model, Dictionary<string, int> created, Dictionary<string, int> manufacturers,
        CancellationToken cancellationToken)
    {
        if (created.TryGetValue(model.Name, out var known))
        {
            return known;
        }

        if (!manufacturers.TryGetValue(model.Manufacturer, out var manufacturerId))
        {
            manufacturerId = await _snipe.CreateManufacturerAsync(connection, model.Manufacturer, cancellationToken);
            manufacturers[model.Manufacturer] = manufacturerId;
        }

        var id = await _snipe.CreateModelAsync(connection, model.Name, model.CategoryId, manufacturerId, model.FieldsetId, cancellationToken);
        created[model.Name] = id;
        return id;
    }

    /// <summary>Each written field Snipe did not keep. Some Snipe versions drop an unknown custom field without an error,
    /// so a write's own "success" proves nothing.</summary>
    internal static List<string> Mismatches(IReadOnlyDictionary<string, object> written, SnipeItAsset readBack)
    {
        var mismatches = new List<string>();
        foreach (var (key, value) in written)
        {
            string? kept;
            switch (key)
            {
                case "name":
                    kept = readBack.Name;
                    break;
                case "model_id":
                    kept = readBack.ModelId?.ToString();
                    break;
                default:
                    if (!SnipeItSettings.CustomFieldColumn.IsMatch(key))
                    {
                        continue;
                    }

                    kept = readBack.CustomFields.TryGetValue(key, out var field) ? field : null;
                    break;
            }

            var wanted = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
            if (!Same(kept, wanted))
            {
                mismatches.Add(kept is null ? $"{key} is missing (is the field in the model's fieldset?)" : $"{key} is '{kept}', not '{wanted}'");
            }
        }

        return mismatches;
    }

    internal static bool Same(string? a, string? b) =>
        string.Equals((a ?? string.Empty).Trim(), (b ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase);

    private async Task<SnipeItRunReport> RecordAsync(SnipeItSettings settings, SnipeItRunReport report, CancellationToken cancellationToken)
    {
        settings.RecordRun(report.AtUtc, report.ToJson());
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return report;
    }

    private static void Add(List<string> list, string entry)
    {
        if (list.Count < SnipeItSync.MaxListEntries)
        {
            list.Add(entry.Length <= 500 ? entry : entry[..500]);
        }
    }

    internal sealed record NewModel(string Name, string Manufacturer, int CategoryId, int FieldsetId);

    internal sealed record Write(
        Host Host,
        SnipeItAsset? Asset,
        IReadOnlyDictionary<string, object> Values,
        IReadOnlyList<SnipeItFieldChange> Changes,
        bool CountsForBreaker,
        NewModel? NewModel);

    internal sealed record Plan(
        int Matched,
        IReadOnlyList<Write> Writes,
        IReadOnlyList<SnipeItSkip> Skipped,
        IReadOnlyList<string> Warnings,
        IReadOnlyDictionary<string, int> ManufacturerIds);

    /// <summary>Builds the plan from what was read; pure, so a dry run and a real run plan exactly alike.</summary>
    internal static class Planner
    {
        public static Plan Build(
            SnipeItSettings settings,
            IReadOnlyList<(Host Host, HardwareInventory Inventory)> hosts,
            IReadOnlyList<SnipeItAsset> assets,
            IReadOnlyList<SnipeItItem> models,
            IReadOnlyList<SnipeItItem> manufacturers)
        {
            var bySerial = assets
                .Where(a => !string.IsNullOrWhiteSpace(a.Serial))
                .GroupBy(a => SnipeItSync.Key(a.Serial))
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            var modelIds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var model in models.OrderBy(m => m.Id))
            {
                modelIds.TryAdd(model.Name.Trim(), model.Id);
            }

            var manufacturerIds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var manufacturer in manufacturers.OrderBy(m => m.Id))
            {
                manufacturerIds.TryAdd(manufacturer.Name.Trim(), manufacturer.Id);
            }

            var tags = assets.Where(a => !string.IsNullOrWhiteSpace(a.AssetTag))
                .ToLookup(a => a.AssetTag!.Trim(), StringComparer.OrdinalIgnoreCase);
            var map = settings.FieldMap;
            var patterns = settings.TabletPatterns;

            var writes = new List<Write>();
            var skipped = new List<SnipeItSkip>();
            var warnings = new List<string>();
            var matched = 0;

            foreach (var (host, inventory) in hosts)
            {
                if (!SnipeItSync.IsUsableSerial(host.SerialNumber))
                {
                    skipped.Add(new SnipeItSkip(host.Hostname, host.SerialNumber, "The serial number is a placeholder or too short to match on."));
                    continue;
                }

                bySerial.TryGetValue(SnipeItSync.Key(host.SerialNumber), out var candidates);
                if (candidates is { Count: > 1 })
                {
                    skipped.Add(new SnipeItSkip(host.Hostname, host.SerialNumber,
                        $"Ambiguous: {candidates.Count} Snipe-IT assets hold this serial (ids {string.Join(", ", candidates.Select(a => a.Id).Order())})."));
                    continue;
                }

                var asset = candidates?.Single();
                var values = new Dictionary<string, object>(StringComparer.Ordinal);
                var changes = new List<SnipeItFieldChange>();
                var countsForBreaker = false;

                if (asset is not null)
                {
                    matched++;
                    if (!SyncSnipeItAssetsCommandHandler.Same(asset.Name, host.Hostname))
                    {
                        values["name"] = host.Hostname;
                        changes.Add(new SnipeItFieldChange("Name", asset.Name, host.Hostname));
                        countsForBreaker = true;
                    }
                }

                // The model.
                NewModel? newModel = null;
                var modelName = SnipeItModelName.Format(inventory.Machine);
                if (modelName is not null && (asset is null || !SyncSnipeItAssetsCommandHandler.Same(asset.ModelName, modelName)))
                {
                    if (modelIds.TryGetValue(modelName, out var modelId))
                    {
                        values["model_id"] = modelId;
                        changes.Add(new SnipeItFieldChange("Model", asset?.ModelName, modelName));
                        countsForBreaker |= asset is not null;
                    }
                    else if (NewModelFor(settings, inventory, modelName, patterns, out var why) is { } model)
                    {
                        newModel = model;
                        changes.Add(new SnipeItFieldChange("Model", asset?.ModelName, modelName + " (new model)"));
                        countsForBreaker |= asset is not null;
                    }
                    else if (asset is not null)
                    {
                        warnings.Add($"{host.Hostname}: model '{modelName}' is not in Snipe-IT and cannot be created ({why}); the model was left as it is.");
                    }
                    else
                    {
                        skipped.Add(new SnipeItSkip(host.Hostname, host.SerialNumber,
                            $"No Snipe-IT asset has this serial, and model '{modelName}' cannot be created: {why}."));
                        continue;
                    }
                }

                // The mapped custom fields: only a known value, and only when it differs.
                foreach (var (fact, column) in map)
                {
                    if (SnipeItFacts.ValueOf(fact, host, inventory, host.HardwareInventoryReportedUtc) is not { } value)
                    {
                        continue;
                    }

                    var old = asset?.CustomFields.TryGetValue(column, out var held) == true ? held : null;
                    if (asset is not null && SyncSnipeItAssetsCommandHandler.Same(old, value))
                    {
                        continue;
                    }

                    values[column] = value;
                    changes.Add(new SnipeItFieldChange(SnipeItFacts.LabelOf(fact), old, value));
                    countsForBreaker |= asset is not null && fact != SnipeItFacts.LastSynced;
                }

                if (asset is not null)
                {
                    if (changes.Count > 0)
                    {
                        writes.Add(new Write(host, asset, values, changes, countsForBreaker, newModel));
                    }

                    continue;
                }

                // A host Snipe does not have: a new asset.
                if (modelName is null)
                {
                    skipped.Add(new SnipeItSkip(host.Hostname, host.SerialNumber,
                        "No Snipe-IT asset has this serial, and the model cannot be named (a virtual machine, or the agent could not read the model, CPU, RAM or disk)."));
                    continue;
                }

                if (settings.NewAssetStatusId is not { } status)
                {
                    skipped.Add(new SnipeItSkip(host.Hostname, host.SerialNumber, "No Snipe-IT asset has this serial, and no status for new assets is set."));
                    continue;
                }

                if (!settings.AutoIncrementTags)
                {
                    if (tags[host.Hostname.Trim()].FirstOrDefault() is { } holder)
                    {
                        skipped.Add(new SnipeItSkip(host.Hostname, host.SerialNumber,
                            $"No Snipe-IT asset has this serial, and asset tag {host.Hostname} is already on asset {holder.Id}."));
                        continue;
                    }

                    values["asset_tag"] = host.Hostname;
                    changes.Insert(0, new SnipeItFieldChange("Asset tag", null, host.Hostname));
                }

                values["name"] = host.Hostname;
                values["serial"] = host.SerialNumber.Trim();
                values["status_id"] = status;
                changes.Insert(0, new SnipeItFieldChange("Name", null, host.Hostname));
                writes.Add(new Write(host, null, values, changes, false, newModel));
            }

            return new Plan(matched, writes, skipped, warnings, manufacturerIds);
        }

        private static NewModel? NewModelFor(
            SnipeItSettings settings, HardwareInventory inventory, string name, IReadOnlyList<string> patterns, out string why)
        {
            var manufacturer = SnipeItModelName.Manufacturer(inventory.Machine?.Manufacturer);
            var chassis = SnipeItModelName.Chassis(inventory.Machine, patterns);
            int? category = chassis switch
            {
                SnipeItChassis.Laptop => settings.LaptopCategoryId,
                SnipeItChassis.Desktop => settings.DesktopCategoryId,
                SnipeItChassis.Tablet => settings.TabletCategoryId,
                _ => null,
            };

            why = manufacturer is null ? "the agent did not report the manufacturer"
                : chassis is null ? "the agent could not tell whether it has a battery, so the category is unknown"
                : category is null ? $"no category is set for a {chassis.Value.ToString().ToLowerInvariant()}"
                : settings.FieldsetId is null ? "no fieldset for new models is set"
                : string.Empty;
            return why.Length == 0 ? new NewModel(name, manufacturer!, category!.Value, settings.FieldsetId!.Value) : null;
        }
    }
}
