using System.Globalization;
using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.HostActivity;
using Kintsugi.Application.Hosts;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.AssetRegister.Commands.PullAssetRegister;

/// <summary>Pulls the asset register once (hourly from <c>AssetRegisterPullBackgroundService</c>, or "Pull now").
/// Null when the pull is not configured and enabled.</summary>
public record PullAssetRegisterCommand : IRequest<AssetRegisterPullResult?>;

/// <summary>
/// Replaces the asset records with what the register serves, all or nothing, and fills in the matching hosts'
/// location and assigned person.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Only a full, healthy answer changes anything.</strong> Unlike the Outlook signature source, where
/// <c>disabled</c> is a kill switch that removes every copy, here every other outcome keeps the records held:
/// </para>
/// <list type="bullet">
/// <item><c>disabled</c> means "the register has no data for you right now", never "every device is unassigned". A
/// register being switched off must not strip every host's person and location.</item>
/// <item>An error of any kind — unreachable, a timeout, a 401 (the register says only that much), a body that is not
/// the contract — records why and changes nothing.</item>
/// <item>A <em>short</em> answer, fewer than <see cref="MinimumShare"/> of the records held, is treated as an error too.
/// The register is built from other systems, and one of them answering half its devices looks exactly like half the
/// fleet being retired; a real halving of the fleet is rare enough to deserve someone looking.</item>
/// </list>
/// <para>
/// <strong>The register wins for the hosts it lists.</strong> Each listed host's <c>Location</c> becomes the office
/// (or the site, when it has no office), and its assigned person becomes the holder — cleared when the register says
/// nobody holds it, since a <c>null</c> holder is a fact there. A <c>null</c> office and site are an absent fact and
/// leave the location alone. <c>ImportHostProfilesCommandHandler</c> leaves those three fields alone on the hosts the
/// register lists, so a CSV import cannot fight the hourly pull. Each change is a <c>HostProfileChanged</c> event by
/// <see cref="Actor"/>, naming fields, never values — the same record an administrator's edit leaves.
/// </para>
/// </remarks>
public class PullAssetRegisterCommandHandler : IRequestHandler<PullAssetRegisterCommand, AssetRegisterPullResult?>
{
    /// <summary>Far beyond any one organisation's computers, and a bound on what one answer can make this server write.</summary>
    public const int MaxDevices = 50_000;

    /// <summary>An answer listing fewer than this share of the records held is refused as short.</summary>
    public const double MinimumShare = 0.5;

    /// <summary>Who the host timeline says changed a profile the pull filled in.</summary>
    public const string Actor = "Asset register";

    private readonly IAssetRegisterSettingsRepository _settings;
    private readonly IAssetRecordRepository _records;
    private readonly IHostRepository _hosts;
    private readonly IAssetRegisterClient _client;
    private readonly IHostEventRecorder _events;
    private readonly IUnitOfWork _unitOfWork;

    public PullAssetRegisterCommandHandler(
        IAssetRegisterSettingsRepository settings,
        IAssetRecordRepository records,
        IHostRepository hosts,
        IAssetRegisterClient client,
        IHostEventRecorder events,
        IUnitOfWork unitOfWork)
    {
        _settings = settings;
        _records = records;
        _hosts = hosts;
        _client = client;
        _events = events;
        _unitOfWork = unitOfWork;
    }

    public async Task<AssetRegisterPullResult?> Handle(PullAssetRegisterCommand request, CancellationToken cancellationToken)
    {
        var settings = await _settings.GetAsync(cancellationToken);
        if (settings is null || !settings.Enabled || !settings.IsConfigured)
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow;
        var held = await _records.GetAllForUpdateAsync(cancellationToken);

        AssetRegisterResponse response;
        try
        {
            response = await _client.FetchAsync(settings.TokenAudience!, cancellationToken);
        }
        catch (ExternalServiceException ex)
        {
            return await Fail(settings, held.Count, ex.Message, now, cancellationToken);
        }

        switch (response.Status)
        {
            case AssetRegisterResponse.StatusDisabled:
                settings.RecordPull(AssetRegisterSettings.StatusDisabled, held.Count, now);
                return await Save(new AssetRegisterPullResult(AssetRegisterSettings.StatusDisabled, held.Count, null), held.Count, now, cancellationToken);

            case AssetRegisterResponse.StatusOk:
                var (devices, problem) = Check(response.Devices);
                if (problem is not null)
                {
                    return await Fail(settings, held.Count, problem, now, cancellationToken);
                }

                if (devices!.Count < held.Count * MinimumShare)
                {
                    return await Fail(
                        settings, held.Count,
                        $"The register listed {devices.Count} devices where {held.Count} are held, fewer than half. That looks like a partial "
                        + "answer, so nothing was changed; the next pull tries again.",
                        now, cancellationToken);
                }

                var bySerial = held.ToDictionary(r => r.SerialNumber, StringComparer.Ordinal);
                foreach (var (serial, device) in devices)
                {
                    if (bySerial.Remove(serial, out var row))
                    {
                        row.Replace(device.Facts, now);
                    }
                    else
                    {
                        await _records.AddAsync(AssetRecord.Create(serial, device.Facts, now), cancellationToken);
                    }
                }

                // Whoever is left was not in this answer: the register no longer lists them.
                _records.Remove(bySerial.Values);
                await FillHostProfilesAsync(devices, now, cancellationToken);
                settings.RecordPull(AssetRegisterSettings.StatusOk, devices.Count, now);
                return await Save(new AssetRegisterPullResult(AssetRegisterSettings.StatusOk, devices.Count, null), held.Count, now, cancellationToken);

            default:
                return await Fail(
                    settings, held.Count,
                    "The register answered with a status that is neither 'ok' nor 'disabled'. Nothing was changed.", now, cancellationToken);
        }
    }

    private async Task FillHostProfilesAsync(IReadOnlyDictionary<string, Device> devices, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var hosts = await _hosts.GetBySerialNumbersAsync(devices.Keys.ToList(), cancellationToken) ?? [];
        foreach (var host in hosts)
        {
            if (!devices.TryGetValue(AssetRecord.NormalizeSerial(host.SerialNumber), out var device))
            {
                continue;
            }

            // Null keeps (an absent office is not "no office"); "" clears (no holder is a fact).
            var changed = host.SetProfile(
                location: Fit(device.Facts.Office ?? device.Facts.Site, Host.MaxProfileTextLength),
                assignedName: Fit(device.HolderName, Host.MaxAssignedNameLength) ?? string.Empty,
                assignedEmail: device.HolderEmail ?? string.Empty);
            if (changed.Count > 0)
            {
                await _events.HostProfileChangedAsync(host.Id, Actor, "From the asset register: " + string.Join(", ", changed), now, cancellationToken);
            }
        }
    }

    /// <summary>Saves the pull, and if the database refuses it records that as the pull's error instead, naming the
    /// exception type only (a database error can quote the values it refused, and those include people's names).</summary>
    private async Task<AssetRegisterPullResult> Save(AssetRegisterPullResult saved, int heldBefore, DateTimeOffset now, CancellationToken cancellationToken)
    {
        try
        {
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return saved;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _unitOfWork.DiscardChanges();
            var settings = await _settings.GetAsync(cancellationToken)
                ?? throw new InvalidOperationException("The asset register settings disappeared during a pull.", ex);
            return await Fail(
                settings, heldBefore,
                $"Saving the pulled records failed ({ex.GetBaseException().GetType().Name}). Nothing was changed; the next pull tries again.",
                now, cancellationToken);
        }
    }

    private async Task<AssetRegisterPullResult> Fail(AssetRegisterSettings settings, int held, string error, DateTimeOffset now, CancellationToken cancellationToken)
    {
        settings.RecordPullFailure(error, now);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return new AssetRegisterPullResult(AssetRegisterSettings.StatusError, held, settings.LastError);
    }

    private sealed record Device(AssetFacts Facts, string? HolderName, string? HolderEmail);

    /// <summary>
    /// Every check over the whole answer before anything is written. A device with no usable serial is skipped rather
    /// than refusing the answer (it could not be matched to anything anyway), and a serial listed twice keeps its last
    /// entry, as the CSV import does. Messages name entries by position, never by their data.
    /// </summary>
    private static (IReadOnlyDictionary<string, Device>? Devices, string? Problem) Check(IReadOnlyList<RegisterDevice?>? devices)
    {
        const string Suffix = " Nothing was changed.";

        if (devices is null)
        {
            return (null, "The register said 'ok' but sent no devices list." + Suffix);
        }

        if (devices.Count > MaxDevices)
        {
            return (null, $"The register sent {devices.Count} devices, more than the {MaxDevices} allowed." + Suffix);
        }

        var parsed = new Dictionary<string, Device>(StringComparer.Ordinal);
        foreach (var entry in devices)
        {
            var serial = entry?.Serial is { } s ? AssetRecord.NormalizeSerial(s) : string.Empty;
            if (entry is null || serial.Length == 0 || serial.Length > AssetRecord.MaxSerialLength)
            {
                continue;
            }

            var facts = new AssetFacts(
                entry.AssetTag,
                entry.Status,
                Date(entry.StatusSince),
                entry.Site,
                entry.Office,
                AssignedPerson.ShortName(entry.OfficeLeader),
                entry.DeviceType,
                Date(entry.RefreshDue),
                Date(entry.WarrantyEnd),
                entry.AssetUrl,
                entry.RegisterUrl,
                (entry.Checks ?? []).OfType<RegisterCheck>().Select(c => new AssetCheck(c.Key ?? "", c.Label ?? "", c.Tag ?? "")).ToList(),
                (entry.Workflows ?? []).OfType<RegisterWorkflow>().Select(w => new AssetWorkflow(w.Kind ?? "", w.State ?? "", Date(w.Since), w.Url)).ToList());

            var email = entry.Holder?.Email?.Trim();
            parsed[serial] = new Device(
                facts,
                AssetRecord.Cut(entry.Holder?.Name),
                AssetRegisterSettings.IsValidEmail(email) && email!.Length <= Host.MaxAssignedEmailLength ? email : null);
        }

        return (parsed, null);
    }

    /// <summary>A <c>yyyy-MM-dd</c> date, or the date part of a longer ISO 8601 value; anything else is null.</summary>
    private static DateOnly? Date(string? value) =>
        value is { Length: >= 10 } && DateOnly.TryParseExact(value[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;

    private static string? Fit(string? value, int max)
    {
        var text = AssetRecord.Cut(value);
        return text is null || text.Length <= max ? text : text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)];
    }
}
