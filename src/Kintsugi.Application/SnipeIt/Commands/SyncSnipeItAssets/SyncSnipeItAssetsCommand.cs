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

    public const string PcKind = "pc";
    public const string MonitorKind = "monitor";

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
    /// assets, or create assets for more than that share of the PCs and monitors in scope, or create any at all while
    /// matching none.
    /// </summary>
    /// <remarks>Since IP-1138 only monitors are ever created (a PC Snipe lacks is listed "Not in Snipe"), but creates still
    /// count, because the worst failure looks like nothing matching: a wrong address, a token that cannot see the assets,
    /// or a serial format change would otherwise create a monitor asset for every monitor in every office, and then do it
    /// again the next hour. A real bulk create still goes through with "Allow this run once".</remarks>
    public static bool Trips(int changed, int matched, int creating, int hosts) =>
        (matched > 0 && changed * 100 > matched * BreakerPercent)
        || (creating > 0 && (matched == 0 || creating * 100 > hosts * BreakerPercent));

    public static string Key(string? serial) => (serial ?? string.Empty).Trim().ToUpperInvariant();

    /// <summary>The script's test for a monitor's EDID serial: at least three characters and not all zeros (many panels
    /// report <c>0</c> or <c>000000</c>, which would make every such monitor one asset).</summary>
    public static bool IsUsableMonitorSerial(string? serial) =>
        serial is not null && serial.Trim().Length >= 3 && serial.Trim().Any(c => c != '0');

    /// <summary>A monitor's model name, as the script made it: <c>&lt;model&gt; &lt;size&gt;inch &lt;W&gt;x&lt;H&gt;</c>, with
    /// <c>Generic</c> for a monitor whose EDID has no friendly name. Null when the size or resolution was not read: the
    /// script wrote <c>0inch</c> and <c>0x0</c> then, which on a flaky read would move the monitor to another model.</summary>
    public static string? MonitorModelName(HardwareMonitor monitor) =>
        monitor is { DiagonalInches: { } inches and > 0, WidthPixels: { } width and > 0, HeightPixels: { } height and > 0 }
            ? $"{(string.IsNullOrWhiteSpace(monitor.Model) ? "Generic" : monitor.Model.Trim())} {inches}inch {width}x{height}"
            : null;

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
    private readonly IPrinterRepository _printers;
    private readonly ISnipeItAssetSnapshotRepository _snapshot;

    public SyncSnipeItAssetsCommandHandler(
        ISnipeItSettingsRepository settings, IHostRepository hosts, ISnipeItClient snipe, IUnitOfWork unitOfWork, IPrinterRepository printers,
        ISnipeItAssetSnapshotRepository snapshot)
    {
        _snapshot = snapshot;
        _settings = settings;
        _hosts = hosts;
        _snipe = snipe;
        _unitOfWork = unitOfWork;
        _printers = printers;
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
        IReadOnlyList<SnipeItAsset> archived = [];
        string? archivedError = null;
        IReadOnlyList<SnipeItItem> models, manufacturers;
        try
        {
            assets = await _snipe.ListAssetsAsync(connection, cancellationToken);
            models = await _snipe.ListAsync(connection, SnipeItList.Models, cancellationToken);
            manufacturers = await _snipe.ListAsync(connection, SnipeItList.Manufacturers, cancellationToken);
            try
            {
                archived = await _snipe.ListArchivedAssetsAsync(connection, cancellationToken);
            }
            catch (ExternalServiceException ex)
            {
                // Only the status report needs them: a failed read leaves it without archived PCs, never stops the sync.
                archivedError = $"Archived assets could not be read, so PCs marked Retired - Disposed are not listed. {ex.Message}";
            }
        }
        catch (ExternalServiceException ex)
        {
            return await RecordAsync(settings,
                SnipeItRunReport.Failure(now, dryRun, $"Nothing was written: Snipe-IT could not be read whole. {ex.Message}", hosts.Count),
                cancellationToken);
        }

        // IP-1320: keep what Snipe said for the Hosts page and the Coverage panel, before anything is planned or written.
        // Only a read, so a dry run and a tripped breaker keep it too. With the archived list unread the table is left
        // alone: it would otherwise drop every archived asset. A failed save is a warning, never a failed sync.
        var snapshotWarning = archivedError is null
            ? await SnipeItSnapshotWriter.WriteAsync(_snapshot, _unitOfWork, assets, archived, now, cancellationToken)
            : null;

        // A failed snapshot save calls DiscardChanges, which clears the whole change tracker and so detaches the settings row
        // loaded above: SpendAllowNextRun and the run report below would then change an entity nobody saves. Read it again
        // (the same tracked row when nothing was detached).
        settings = await _settings.GetAsync(cancellationToken) ?? settings;

        // The office internet addresses are the Printers page's (SnipeItOffice): one list, read once per run.
        var offices = await _printers.GetSettingsAsync(cancellationToken);
        var plan = Planner.Build(settings, hosts, assets, models, manufacturers, offices, archived);
        if (!dryRun)
        {
            // "Allow this run once" is spent by the next real run that gets as far as a plan, whatever that run turns out
            // to need. A run that could not read Snipe has not used it.
            settings.SpendAllowNextRun();
        }

        // Monitors count toward the breaker with the PCs (IP-1137): a matched monitor is one more asset that could change,
        // a monitor in scope one more that could be created.
        var matchedAll = plan.Matched + plan.Monitors.Matched;
        var inScope = hosts.Count + plan.Monitors.Monitors;
        var changed = plan.Writes.Count(w => w.Asset is not null && w.CountsForBreaker);
        var creating = plan.Writes.Count(w => w.Asset is null);
        var tripped = SnipeItSync.Trips(changed, matchedAll, creating, inScope);
        var breaker = new SnipeItBreakerVerdict(changed, matchedAll, SnipeItSync.BreakerPercent, tripped, tripped && allowOnce && !dryRun,
            creating, inScope);

        var planned = plan.Writes.Take(SnipeItSync.MaxPlanEntries)
            .Select(w => new SnipeItPlannedAsset(w.Host.Hostname, w.Serial ?? w.Host.SerialNumber, w.Asset?.Id, w.Asset is null ? "create" : "update",
                w.Changes, w.Kind))
            .ToList();
        var updates = plan.Writes.Count(w => w.Kind == SnipeItSync.PcKind);
        var unchanged = plan.Matched - updates;
        var skipped = plan.Skipped.Take(SnipeItSync.MaxListEntries).ToList();
        var notInSnipe = plan.NotInSnipe.Take(SnipeItSync.MaxListEntries).ToList();
        var statusHosts = plan.StatusHosts?.Take(SnipeItSync.MaxListEntries).ToList();
        var warnings = plan.Warnings.Concat(archivedError is null ? [] : [archivedError]).Concat(snapshotWarning is null ? [] : [snapshotWarning]).Take(SnipeItSync.MaxListEntries).ToList();
        var truncated = plan.Writes.Count > SnipeItSync.MaxPlanEntries;

        if (dryRun || (tripped && !allowOnce))
        {
            var error = dryRun
                ? null
                : $"Nothing was written: this run would change {changed} of {matchedAll} matched assets and create {creating} of "
                  + $"{inScope} PCs and monitors in scope, past the change breaker ({SnipeItSync.BreakerPercent}% of either, or any "
                  + "create when nothing matched). Check the plan, then use \"Allow this run once\" if the change is meant.";
            return await RecordAsync(settings,
                new SnipeItRunReport(now, dryRun, !tripped || dryRun, error, hosts.Count, plan.Matched, plan.NotInSnipe.Count, updates,
                    unchanged, 0, breaker, skipped, [], warnings, planned, truncated, plan.Monitors, notInSnipe, plan.StatusCounts, statusHosts),
                cancellationToken);
        }

        var failures = new List<string>();
        int updated = 0, failed = 0, inARow = 0;
        int monitorsCreated = 0, monitorsUpdated = 0, monitorsCheckedOut = 0;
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
                    if (values.Count > 0)
                    {
                        await _snipe.UpdateAssetAsync(connection, id, values, cancellationToken);
                    }
                }
                else
                {
                    id = await _snipe.CreateAssetAsync(connection, values, cancellationToken);
                }

                // The one checkout the sync makes: a monitor to its office's location (IP-1137).
                if (write.CheckoutTo is { } location)
                {
                    await _snipe.CheckoutToLocationAsync(connection, id, location, cancellationToken);
                }

                var readBack = await _snipe.GetAssetAsync(connection, id, cancellationToken);
                var mismatches = Mismatches(values, readBack);
                if (write.CheckoutTo is { } wanted && (readBack.AssignedTo is not { Type: "location" } || readBack.AssignedTo.Id != wanted))
                {
                    mismatches.Add($"it is not checked out to location {wanted}");
                }

                var what = write.Kind == SnipeItSync.MonitorKind ? $"monitor {write.Serial}, asset {id}" : $"asset {id}";
                if (mismatches.Count > 0)
                {
                    failed++;
                    Add(failures, $"{write.Host.Hostname}: {what} did not keep what was written ({string.Join("; ", mismatches)}).");
                }
                else if (write.Kind == SnipeItSync.MonitorKind)
                {
                    monitorsCreated += write.Asset is null ? 1 : 0;
                    monitorsUpdated += write.Asset is not null && values.Count > 0 ? 1 : 0;
                    monitorsCheckedOut += write.CheckoutTo is not null ? 1 : 0;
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
                Add(failures, write.Kind == SnipeItSync.MonitorKind
                    ? $"{write.Host.Hostname}: monitor {write.Serial}: {ex.Message}"
                    : $"{write.Host.Hostname}: {ex.Message}");
                if (++inARow >= SnipeItSync.MaxConsecutiveFailures)
                {
                    Add(failures, $"Stopped after {SnipeItSync.MaxConsecutiveFailures} failed writes in a row; the rest were not tried.");
                    break;
                }
            }
        }

        return await RecordAsync(settings,
            new SnipeItRunReport(now, false, true, null, hosts.Count, plan.Matched, plan.NotInSnipe.Count, updated, unchanged, failed,
                breaker, skipped, failures, warnings, planned, truncated,
                plan.Monitors with { Created = monitorsCreated, Updated = monitorsUpdated, CheckedOut = monitorsCheckedOut }, notInSnipe, plan.StatusCounts, statusHosts),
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

        var id = await _snipe.CreateModelAsync(connection, model.Name, model.CategoryId, manufacturerId, model.FieldsetId, cancellationToken,
            model.ModelNumber);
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
                case "asset_tag":
                    kept = readBack.AssetTag;
                    break;
                case "rtd_location_id":
                    kept = readBack.RtdLocationId?.ToString();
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

    internal sealed record NewModel(string Name, string Manufacturer, int CategoryId, int FieldsetId, string? ModelNumber = null);

    /// <summary>One asset to write. A PC's is always an update (<see cref="Asset"/> set): the sync never creates a PC
    /// (IP-1138). A monitor's (<see cref="Kind"/> <c>monitor</c>) carries its own <see cref="Serial"/>, is a create when
    /// <see cref="Asset"/> is null and, when it is not checked out yet, the location to check it out to.</summary>
    internal sealed record Write(
        Host Host,
        SnipeItAsset? Asset,
        IReadOnlyDictionary<string, object> Values,
        IReadOnlyList<SnipeItFieldChange> Changes,
        bool CountsForBreaker,
        NewModel? NewModel,
        string Kind = SnipeItSync.PcKind,
        string? Serial = null,
        int? CheckoutTo = null);

    internal sealed record Plan(
        int Matched,
        IReadOnlyList<Write> Writes,
        IReadOnlyList<SnipeItSkip> Skipped,
        IReadOnlyList<string> Warnings,
        IReadOnlyDictionary<string, int> ManufacturerIds,
        SnipeItMonitorSummary Monitors,
        IReadOnlyList<SnipeItNotInSnipe> NotInSnipe,
        IReadOnlyDictionary<string, int>? StatusCounts = null,
        IReadOnlyList<SnipeItHostStatus>? StatusHosts = null);

    /// <summary>Builds the plan from what was read; pure, so a dry run and a real run plan exactly alike.</summary>
    internal static class Planner
    {
        public static Plan Build(
            SnipeItSettings settings,
            IReadOnlyList<(Host Host, HardwareInventory Inventory)> hosts,
            IReadOnlyList<SnipeItAsset> assets,
            IReadOnlyList<SnipeItItem> models,
            IReadOnlyList<SnipeItItem> manufacturers,
            PrinterSettings? offices = null,
            IReadOnlyList<SnipeItAsset>? archived = null)
        {
            var archivedBySerial = (archived ?? [])
                .Where(a => !string.IsNullOrWhiteSpace(a.Serial))
                .GroupBy(a => SnipeItSync.Key(a.Serial))
                .Where(g => g.Count() == 1)
                .ToDictionary(g => g.Key, g => g.Single(), StringComparer.Ordinal);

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
            var notInSnipe = new List<SnipeItNotInSnipe>();
            var statusCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var statusHosts = new List<SnipeItHostStatus>();
            var matched = 0;

            // Counts every status; lists a PC whose status is anything but deployable (archived, undeployable, pending), so
            // Pending Disposal and Pending Wipe show beside Retired and Missing.
            void AddStatus(Host host, SnipeItAsset asset)
            {
                if (string.IsNullOrWhiteSpace(asset.StatusName))
                {
                    return;
                }

                statusCounts[asset.StatusName] = statusCounts.GetValueOrDefault(asset.StatusName) + 1;
                if (asset.StatusType is not (null or "deployable"))
                {
                    statusHosts.Add(new SnipeItHostStatus(host.Hostname, host.SerialNumber.Trim(), asset.StatusName, asset.StatusType, host.LastSeenUtc));
                }
            }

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

                // A PC Snipe does not have is listed, never created (IP-1138). Snipe owns the asset tag: a sticker is put
                // on at provisioning and recorded then, so a sync-created asset would carry a placeholder tag, and once
                // provisioning recorded the PC itself its serial would be on two assets and skipped as ambiguous for good.
                // Not a write, not an error, and not counted by the breaker or the failed-write limit.
                if (candidates is null && archivedBySerial.TryGetValue(SnipeItSync.Key(host.SerialNumber), out var gone))
                {
                    // Only an archived asset holds this serial: the PC is finished with in Snipe, not missing from it.
                    AddStatus(host, gone);
                    continue;
                }

                if (candidates?.Single() is not { } asset)
                {
                    notInSnipe.Add(new SnipeItNotInSnipe(host.Hostname, host.SerialNumber.Trim(), host.LastSeenUtc));
                    continue;
                }

                AddStatus(host, asset);

                var values = new Dictionary<string, object>(StringComparer.Ordinal);
                var changes = new List<SnipeItFieldChange>();
                var countsForBreaker = false;

                matched++;
                if (!SyncSnipeItAssetsCommandHandler.Same(asset.Name, host.Hostname))
                {
                    values["name"] = host.Hostname;
                    changes.Add(new SnipeItFieldChange("Name", asset.Name, host.Hostname));
                    countsForBreaker = true;
                }

                // The model. A PC whose model changed (new RAM or disk moves it to another model name) may need that model
                // created, in its chassis' category: the category map, tablet patterns and fieldset stay for this.
                NewModel? newModel = null;
                var modelName = SnipeItModelName.Format(inventory.Machine);
                if (modelName is not null && !SyncSnipeItAssetsCommandHandler.Same(asset.ModelName, modelName))
                {
                    if (modelIds.TryGetValue(modelName, out var modelId))
                    {
                        values["model_id"] = modelId;
                        changes.Add(new SnipeItFieldChange("Model", asset.ModelName, modelName));
                        countsForBreaker = true;
                    }
                    else if (NewModelFor(settings, inventory, modelName, patterns, out var why) is { } model)
                    {
                        newModel = model;
                        changes.Add(new SnipeItFieldChange("Model", asset.ModelName, modelName + " (new model)"));
                        countsForBreaker = true;
                    }
                    else
                    {
                        warnings.Add($"{host.Hostname}: model '{modelName}' is not in Snipe-IT and cannot be created ({why}); the model was left as it is.");
                    }
                }

                // The mapped custom fields: only a known value, and only when it differs.
                foreach (var (fact, column) in map)
                {
                    if (SnipeItFacts.ValueOf(fact, host, inventory, host.HardwareInventoryReportedUtc) is not { } value)
                    {
                        continue;
                    }

                    var old = asset.CustomFields.TryGetValue(column, out var held) ? held : null;
                    if (SyncSnipeItAssetsCommandHandler.Same(old, value))
                    {
                        continue;
                    }

                    values[column] = value;
                    changes.Add(new SnipeItFieldChange(SnipeItFacts.LabelOf(fact), old, value));
                    countsForBreaker |= fact != SnipeItFacts.LastSynced;
                }

                if (changes.Count > 0)
                {
                    writes.Add(new Write(host, asset, values, changes, countsForBreaker, newModel));
                }
            }

            var monitors = Monitors(settings, offices, hosts, bySerial, tags, modelIds, manufacturerIds, writes, skipped, warnings);
            return new Plan(matched, writes, skipped, warnings, manufacturerIds, monitors, notInSnipe, statusCounts, statusHosts);
        }

        /// <summary>
        /// The monitor half (IP-1137), the NinjaOne script's monitor sync on the server: for each PC the server places in
        /// an office (<see cref="SnipeItOffice.Place"/>), each monitor it reported is found by serial, created or brought
        /// up to date, and checked out to the office's location. See "Snipe-IT: monitors" in src/CLAUDE.md.
        /// </summary>
        /// <remarks>
        /// <para>A PC not in an office leaves its monitors alone: a monitor seen at home is not moved. A PC whose
        /// inventory has no monitor list (the agent could not read it) leaves them alone too; nothing is ever checked
        /// in or cleared because a report lacks it.</para>
        /// <para>A serial on an asset of another category is skipped and reported, so a PC is never overwritten; the
        /// script's "recovery" of its own older runs' assets is not ported. An ambiguous serial is skipped, as a PC's.</para>
        /// </remarks>
        private static SnipeItMonitorSummary Monitors(
            SnipeItSettings settings,
            PrinterSettings? offices,
            IReadOnlyList<(Host Host, HardwareInventory Inventory)> hosts,
            IReadOnlyDictionary<string, List<SnipeItAsset>> bySerial,
            ILookup<string, SnipeItAsset> tags,
            IReadOnlyDictionary<string, int> modelIds,
            IReadOnlyDictionary<string, int> manufacturerIds,
            List<Write> writes,
            List<SnipeItSkip> skipped,
            List<string> warnings)
        {
            if (!settings.MonitorsConfigured)
            {
                return new SnipeItMonitorSummary(
                    "Monitors are not synced: set the monitor category, fieldset, status and tag prefix.", 0, hosts.Count, 0, 0, 0, 0, 0, 0);
            }

            var category = settings.MonitorCategoryId!.Value;
            var prefix = settings.MonitorTagPrefix!;
            int inOffice = 0, notInOffice = 0, seen = 0, matched = 0, creates = 0, updates = 0, checkouts = 0, unchanged = 0;
            var taken = new Dictionary<string, string>(StringComparer.Ordinal);

            // Newest report first, so a monitor that moved between two PCs this hour goes with the one that saw it last.
            foreach (var (host, inventory) in hosts.OrderByDescending(x => x.Host.HardwareInventoryReportedUtc)
                         .ThenBy(x => x.Host.Hostname, StringComparer.OrdinalIgnoreCase))
            {
                var place = SnipeItOffice.Place(host, offices, settings);
                if (!place.InOffice)
                {
                    notInOffice++;
                    continue;
                }

                inOffice++;
                var location = place.LocationId!.Value;
                foreach (var monitor in inventory.Monitors ?? [])
                {
                    var serial = monitor.Serial.Trim();
                    void Skip(string reason) => skipped.Add(new SnipeItSkip(host.Hostname, serial, reason, SnipeItSync.MonitorKind));

                    if (!SnipeItSync.IsUsableMonitorSerial(serial))
                    {
                        Skip("The monitor's serial is too short or all zeros to match on.");
                        continue;
                    }

                    var key = SnipeItSync.Key(serial);
                    if (taken.TryGetValue(key, out var other))
                    {
                        Skip($"{other} reported this monitor too, more recently; it is synced from there.");
                        continue;
                    }

                    taken[key] = host.Hostname;
                    seen++;

                    bySerial.TryGetValue(key, out var candidates);
                    if (candidates is { Count: > 1 })
                    {
                        Skip($"Ambiguous: {candidates.Count} Snipe-IT assets hold this serial (ids {string.Join(", ", candidates.Select(a => a.Id).Order())}).");
                        continue;
                    }

                    var asset = candidates?.Single();
                    if (asset is not null && asset.CategoryId != category)
                    {
                        Skip($"Snipe-IT asset {asset.Id} holds this serial in another category ({(asset.CategoryId is { } c ? c.ToString() : "unknown")}), "
                             + "so it is left alone: a PC is never overwritten with a monitor.");
                        continue;
                    }

                    var tag = $"{prefix}-{serial}";
                    var values = new Dictionary<string, object>(StringComparer.Ordinal);
                    var changes = new List<SnipeItFieldChange>();

                    // The model, under the monitor's own maker (its EDID code, as the script used it).
                    NewModel? newModel = null;
                    var modelName = SnipeItSync.MonitorModelName(monitor);
                    if (modelName is not null && (asset is null || !SyncSnipeItAssetsCommandHandler.Same(asset.ModelName, modelName)))
                    {
                        if (modelIds.TryGetValue(modelName, out var modelId))
                        {
                            values["model_id"] = modelId;
                            changes.Add(new SnipeItFieldChange("Model", asset?.ModelName, modelName));
                        }
                        else if (monitor.ManufacturerCode is { } maker && settings.MonitorFieldsetId is { } fieldset)
                        {
                            newModel = new NewModel(modelName, maker, category, fieldset,
                                string.IsNullOrWhiteSpace(monitor.Model) ? null : monitor.Model.Trim());
                            changes.Add(new SnipeItFieldChange("Model", asset?.ModelName, modelName + " (new model)"));
                        }
                        else if (asset is not null)
                        {
                            warnings.Add($"{host.Hostname}: monitor {serial}'s model '{modelName}' is not in Snipe-IT and cannot be created (the agent did not report its maker); the model was left as it is.");
                        }
                        else
                        {
                            Skip($"No Snipe-IT asset has this serial, and model '{modelName}' cannot be created: the agent did not report the monitor's maker.");
                            continue;
                        }
                    }

                    if (asset is null && modelName is null)
                    {
                        Skip("No Snipe-IT asset has this serial, and the model cannot be named: the agent did not read the monitor's size or resolution.");
                        continue;
                    }

                    // The tag is the monitor's to write (unlike a PC's), unless another asset already holds it.
                    var holder = tags[tag].FirstOrDefault(a => asset is null || a.Id != asset.Id);
                    if (asset is null && holder is not null)
                    {
                        Skip($"No Snipe-IT asset has this serial, and asset tag {tag} is already on asset {holder.Id}.");
                        continue;
                    }

                    if (asset is not null && !SyncSnipeItAssetsCommandHandler.Same(asset.Name, tag))
                    {
                        values["name"] = tag;
                        changes.Add(new SnipeItFieldChange("Name", asset.Name, tag));
                    }

                    if (asset is not null && !SyncSnipeItAssetsCommandHandler.Same(asset.AssetTag, tag))
                    {
                        if (holder is null)
                        {
                            values["asset_tag"] = tag;
                            changes.Add(new SnipeItFieldChange("Asset tag", asset.AssetTag, tag));
                        }
                        else
                        {
                            warnings.Add($"{host.Hostname}: monitor {serial}'s tag was left as it is: {tag} is already on asset {holder.Id}.");
                        }
                    }

                    if (asset is null || asset.RtdLocationId != location)
                    {
                        values["rtd_location_id"] = location;
                        changes.Add(new SnipeItFieldChange("Default location", asset?.RtdLocationId?.ToString(), location.ToString()));
                    }

                    if (settings.MonitorUserColumn is { } userColumn && host.LastLoggedInUser is { } user)
                    {
                        var old = asset?.CustomFields.TryGetValue(userColumn, out var held) == true ? held : null;
                        if (asset is null || !SyncSnipeItAssetsCommandHandler.Same(old, user))
                        {
                            values[userColumn] = user;
                            changes.Add(new SnipeItFieldChange("User", old, user));
                        }
                    }

                    // Checked out to the office only when it is checked out to nothing. One checked out elsewhere (a person,
                    // another office) would need checking in first, which the sync never does: Snipe refuses a second checkout,
                    // and the API user may not check in.
                    int? checkoutTo = null;
                    var assigned = asset?.AssignedTo;
                    if (assigned is null)
                    {
                        checkoutTo = location;
                        changes.Add(new SnipeItFieldChange("Checked out to", null, $"location {location}"));
                    }
                    else if (assigned.Type != "location" || assigned.Id != location)
                    {
                        warnings.Add($"{host.Hostname}: monitor {serial} (asset {asset!.Id}) is checked out to {assigned.Type} "
                                     + $"{assigned.Name ?? assigned.Id.ToString()}, not location {location}; check it in in Snipe-IT for the sync to move it.");
                    }

                    if (asset is not null)
                    {
                        matched++;
                        if (changes.Count == 0)
                        {
                            unchanged++;
                            continue;
                        }

                        updates += values.Count > 0 || newModel is not null ? 1 : 0;
                        checkouts += checkoutTo is not null ? 1 : 0;
                        writes.Add(new Write(host, asset, values, changes, true, newModel, SnipeItSync.MonitorKind, serial, checkoutTo));
                        continue;
                    }

                    values["name"] = tag;
                    values["asset_tag"] = tag;
                    values["serial"] = serial;
                    values["status_id"] = settings.MonitorStatusId!.Value;
                    changes.Insert(0, new SnipeItFieldChange("Asset tag", null, tag));
                    changes.Insert(0, new SnipeItFieldChange("Name", null, tag));
                    creates++;
                    checkouts++;
                    writes.Add(new Write(host, null, values, changes, false, newModel, SnipeItSync.MonitorKind, serial, checkoutTo));
                }
            }

            var note = offices is null || offices.OfficePublicAddresses.Count == 0
                ? "No office internet addresses are saved on the Printers page, so no PC counts as in an office and no monitor was looked at."
                : null;
            return new SnipeItMonitorSummary(note, inOffice, notInOffice, seen, matched, creates, updates, checkouts, unchanged);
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
