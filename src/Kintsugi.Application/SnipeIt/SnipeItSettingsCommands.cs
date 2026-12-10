using FluentValidation;
using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.SnipeIt;

/// <summary>
/// Settings > Snipe-IT as the page sees it (<c>GET</c>/<c>PUT /api/admin/snipe-it-settings</c>), with the last run's
/// report. The token is never returned: <see cref="HasToken"/> says only whether one is stored, the contract
/// <c>VantaSettingsDto</c> has, and the reason a blank token on save keeps the stored one. Mirrored by hand in
/// <c>web/lib/data/models/snipe_it_mapper.dart</c>.
/// </summary>
/// <param name="Facts">Every fact the field map may use, key and label, so the page lists what the server can send
/// rather than a copy of it.</param>
/// <param name="OfficeAddressesSaved">Whether the Printers page holds any office internet address. With none, no PC is in
/// an office and no monitor is synced (IP-1137, fail closed), which the page says.</param>
public record SnipeItSettingsDto(
    string? Url,
    bool HasToken,
    bool IsConnected,
    bool Enabled,
    bool DryRun,
    bool AllowNextRun,
    bool AutoIncrementTags,
    int? NewAssetStatusId,
    int? LaptopCategoryId,
    int? DesktopCategoryId,
    int? TabletCategoryId,
    int? FieldsetId,
    IReadOnlyDictionary<string, string> FieldMap,
    IReadOnlyList<string> TabletPatterns,
    IReadOnlyList<SnipeItFactDto> Facts,
    DateTimeOffset? LastRunUtc,
    SnipeItRunReport? LastRun,
    int? MonitorCategoryId = null,
    int? MonitorFieldsetId = null,
    int? MonitorStatusId = null,
    string? MonitorTagPrefix = null,
    string? MonitorUserColumn = null,
    IReadOnlyList<SnipeItOfficeNetwork>? OfficeNetworks = null,
    bool OfficeAddressesSaved = false);

public record SnipeItFactDto(string Key, string Label);

/// <summary>What the pickers on the settings page choose from, read live from Snipe-IT through the stored connection
/// (<c>GET /api/admin/snipe-it-settings/options</c>). Custom fields carry <c>db_column_name</c>, which is what the
/// field map stores.</summary>
public record SnipeItOptionsDto(
    IReadOnlyList<SnipeItField> Fields,
    IReadOnlyList<SnipeItItem> StatusLabels,
    IReadOnlyList<SnipeItItem> Categories,
    IReadOnlyList<SnipeItItem> Fieldsets,
    IReadOnlyList<SnipeItItem>? Locations = null);

public record GetSnipeItSettingsQuery : IRequest<SnipeItSettingsDto>;

public class GetSnipeItSettingsQueryHandler : IRequestHandler<GetSnipeItSettingsQuery, SnipeItSettingsDto>
{
    private readonly ISnipeItSettingsRepository _settings;
    private readonly IPrinterRepository? _printers;

    public GetSnipeItSettingsQueryHandler(ISnipeItSettingsRepository settings, IPrinterRepository? printers = null)
    {
        _settings = settings;
        _printers = printers;
    }

    public async Task<SnipeItSettingsDto> Handle(GetSnipeItSettingsQuery request, CancellationToken cancellationToken) =>
        ToDto(await _settings.GetAsync(cancellationToken), await OfficeAddressesSavedAsync(_printers, cancellationToken));

    /// <summary>Whether the Printers page holds an office internet address: the monitor sync's "in an office" list.</summary>
    public static async Task<bool> OfficeAddressesSavedAsync(IPrinterRepository? printers, CancellationToken cancellationToken) =>
        printers is not null && (await printers.GetSettingsAsync(cancellationToken))?.OfficePublicAddresses.Count > 0;

    public static SnipeItSettingsDto ToDto(SnipeItSettings? s, bool officeAddressesSaved = false)
    {
        var facts = SnipeItFacts.All.Select(f => new SnipeItFactDto(f.Key, f.Label)).ToList();
        return s is null
            ? new SnipeItSettingsDto(null, false, false, false, true, false, false, null, null, null, null, null,
                new Dictionary<string, string>(), SnipeItSettings.DefaultTabletPatterns, facts, null, null,
                OfficeNetworks: [], OfficeAddressesSaved: officeAddressesSaved)
            : new SnipeItSettingsDto(
                s.Url,
                s.Token is not null,
                s.IsConnected,
                s.Enabled,
                s.DryRun,
                s.AllowNextRun,
                s.AutoIncrementTags,
                s.NewAssetStatusId,
                s.LaptopCategoryId,
                s.DesktopCategoryId,
                s.TabletCategoryId,
                s.FieldsetId,
                s.FieldMap,
                s.TabletPatterns,
                facts,
                s.LastRunUtc,
                SnipeItRunReport.FromJson(s.LastRunJson),
                s.MonitorCategoryId,
                s.MonitorFieldsetId,
                s.MonitorStatusId,
                s.MonitorTagPrefix,
                s.MonitorUserColumn,
                s.OfficeNetworks,
                officeAddressesSaved);
    }
}

/// <summary>Saves Settings > Snipe-IT. A blank token keeps the stored one; a null tablet list means the defaults; a null
/// office network list means none (the page always sends the whole table).</summary>
public record UpdateSnipeItSettingsCommand(
    string? Url,
    string? Token,
    bool Enabled,
    bool DryRun,
    bool AutoIncrementTags,
    int? NewAssetStatusId,
    int? LaptopCategoryId,
    int? DesktopCategoryId,
    int? TabletCategoryId,
    int? FieldsetId,
    IReadOnlyDictionary<string, string>? FieldMap,
    IReadOnlyList<string>? TabletPatterns,
    int? MonitorCategoryId = null,
    int? MonitorFieldsetId = null,
    int? MonitorStatusId = null,
    string? MonitorTagPrefix = null,
    string? MonitorUserColumn = null,
    IReadOnlyList<SnipeItOfficeNetwork>? OfficeNetworks = null) : IRequest<SnipeItSettingsDto>
{
    // The token must never reach a log line through a record's generated ToString.
    public override string ToString() => $"UpdateSnipeItSettingsCommand {{ Url = {Url}, Enabled = {Enabled}, DryRun = {DryRun} }}";
}

public class UpdateSnipeItSettingsCommandValidator : AbstractValidator<UpdateSnipeItSettingsCommand>
{
    public UpdateSnipeItSettingsCommandValidator()
    {
        RuleFor(c => c.Url)
            .MaximumLength(SnipeItSettings.MaxUrlLength)
            .Must(u => SnipeItSettings.IsHttpsUrl(u!.Trim()))
            .WithMessage("Enter the Snipe-IT address as an absolute https:// URL: the API token is sent to it.")
            .When(c => !string.IsNullOrWhiteSpace(c.Url));
        RuleFor(c => c.Token).MaximumLength(SnipeItSettings.MaxTokenLength);
        RuleFor(c => c.NewAssetStatusId).GreaterThan(0);
        RuleFor(c => c.LaptopCategoryId).GreaterThan(0);
        RuleFor(c => c.DesktopCategoryId).GreaterThan(0);
        RuleFor(c => c.TabletCategoryId).GreaterThan(0);
        RuleFor(c => c.FieldsetId).GreaterThan(0);
        RuleFor(c => c.MonitorCategoryId).GreaterThan(0);
        RuleFor(c => c.MonitorFieldsetId).GreaterThan(0);
        RuleFor(c => c.MonitorStatusId).GreaterThan(0);
        RuleFor(c => c.MonitorTagPrefix)
            .Must(p => p!.Trim().Length <= SnipeItSettings.MaxMonitorTagPrefixLength && SnipeItSettings.MonitorTagPrefixPattern.IsMatch(p.Trim()))
            .WithMessage($"Up to {SnipeItSettings.MaxMonitorTagPrefixLength} letters, digits, '.', '_' or '-', starting with a letter or digit.")
            .When(c => !string.IsNullOrWhiteSpace(c.MonitorTagPrefix));
        RuleFor(c => c.MonitorUserColumn)
            .Must(u => SnipeItSettings.CustomFieldColumn.IsMatch(u!.Trim()))
            .WithMessage("Pick a Snipe-IT custom field: its column starts with _snipeit_.")
            .When(c => !string.IsNullOrWhiteSpace(c.MonitorUserColumn));
        RuleFor(c => c.OfficeNetworks!.Count)
            .LessThanOrEqualTo(SnipeItSettings.MaxOfficeNetworks)
            .OverridePropertyName(nameof(UpdateSnipeItSettingsCommand.OfficeNetworks))
            .When(c => c.OfficeNetworks is not null);
        RuleFor(c => c.TabletPatterns!.Count)
            .LessThanOrEqualTo(SnipeItSettings.MaxTabletPatterns)
            .OverridePropertyName(nameof(UpdateSnipeItSettingsCommand.TabletPatterns))
            .When(c => c.TabletPatterns is not null);
        RuleForEach(c => c.FieldMap)
            .Must(e => SnipeItFacts.Keys.Contains(e.Key))
            .WithMessage("That is not a fact this server can send to Snipe-IT.")
            .Must(e => string.IsNullOrWhiteSpace(e.Value) || SnipeItSettings.CustomFieldColumn.IsMatch(e.Value.Trim()))
            .WithMessage("Pick a Snipe-IT custom field: its column starts with _snipeit_.")
            .When(c => c.FieldMap is not null);
    }
}

public class UpdateSnipeItSettingsCommandHandler : IRequestHandler<UpdateSnipeItSettingsCommand, SnipeItSettingsDto>
{
    private readonly ISnipeItSettingsRepository _repository;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IPrinterRepository? _printers;

    public UpdateSnipeItSettingsCommandHandler(ISnipeItSettingsRepository repository, IUnitOfWork unitOfWork, IPrinterRepository? printers = null)
    {
        _repository = repository;
        _unitOfWork = unitOfWork;
        _printers = printers;
    }

    public async Task<SnipeItSettingsDto> Handle(UpdateSnipeItSettingsCommand r, CancellationToken cancellationToken)
    {
        var values = new SnipeItSettingsValues(r.Url, r.Token, r.Enabled, r.DryRun, r.AutoIncrementTags, r.NewAssetStatusId,
            r.LaptopCategoryId, r.DesktopCategoryId, r.TabletCategoryId, r.FieldsetId, r.FieldMap, r.TabletPatterns,
            r.MonitorCategoryId, r.MonitorFieldsetId, r.MonitorStatusId, r.MonitorTagPrefix, r.MonitorUserColumn, r.OfficeNetworks);
        var settings = await _repository.GetAsync(cancellationToken);
        if (settings is null)
        {
            settings = SnipeItSettings.Create(values, SnipeItFacts.Keys);
            await _repository.AddAsync(settings, cancellationToken);
        }
        else
        {
            settings.Update(values, SnipeItFacts.Keys);
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return GetSnipeItSettingsQueryHandler.ToDto(settings,
            await GetSnipeItSettingsQueryHandler.OfficeAddressesSavedAsync(_printers, cancellationToken));
    }
}

/// <summary>"Allow this run once": the next real run writes even past the change breaker
/// (<c>POST /api/admin/snipe-it-settings/allow-next-run</c>).</summary>
public record AllowNextSnipeItRunCommand : IRequest<SnipeItSettingsDto>;

public class AllowNextSnipeItRunCommandHandler : IRequestHandler<AllowNextSnipeItRunCommand, SnipeItSettingsDto>
{
    private readonly ISnipeItSettingsRepository _repository;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IPrinterRepository? _printers;

    public AllowNextSnipeItRunCommandHandler(ISnipeItSettingsRepository repository, IUnitOfWork unitOfWork, IPrinterRepository? printers = null)
    {
        _repository = repository;
        _unitOfWork = unitOfWork;
        _printers = printers;
    }

    public async Task<SnipeItSettingsDto> Handle(AllowNextSnipeItRunCommand request, CancellationToken cancellationToken)
    {
        var settings = await _repository.GetAsync(cancellationToken)
            ?? throw new ConflictException("Save the Snipe-IT settings first.");
        settings.AllowNextRunOnce();
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return GetSnipeItSettingsQueryHandler.ToDto(settings,
            await GetSnipeItSettingsQueryHandler.OfficeAddressesSavedAsync(_printers, cancellationToken));
    }
}

/// <summary>Reads the pickers' choices from Snipe-IT through the stored connection.</summary>
public record GetSnipeItOptionsQuery : IRequest<SnipeItOptionsDto>;

public class GetSnipeItOptionsQueryHandler : IRequestHandler<GetSnipeItOptionsQuery, SnipeItOptionsDto>
{
    private readonly ISnipeItSettingsRepository _settings;
    private readonly ISnipeItClient _snipe;

    public GetSnipeItOptionsQueryHandler(ISnipeItSettingsRepository settings, ISnipeItClient snipe)
    {
        _settings = settings;
        _snipe = snipe;
    }

    public async Task<SnipeItOptionsDto> Handle(GetSnipeItOptionsQuery request, CancellationToken cancellationToken)
    {
        var connection = SnipeItConnection.From(await _settings.GetAsync(cancellationToken))
            ?? throw new ConflictException("Save the Snipe-IT address and API token first.");

        return new SnipeItOptionsDto(
            (await _snipe.ListFieldsAsync(connection, cancellationToken)).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList(),
            Sorted(await _snipe.ListAsync(connection, SnipeItList.StatusLabels, cancellationToken)),
            Sorted(await _snipe.ListAsync(connection, SnipeItList.Categories, cancellationToken)),
            Sorted(await _snipe.ListAsync(connection, SnipeItList.Fieldsets, cancellationToken)),
            Sorted(await _snipe.ListAsync(connection, SnipeItList.Locations, cancellationToken)));
    }

    private static List<SnipeItItem> Sorted(IReadOnlyList<SnipeItItem> items) =>
        items.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
}

/// <summary>Reads a bulk paste of office networks (<c>POST /api/admin/snipe-it-settings/office-networks/parse</c>). Saves
/// nothing: the page adds what was taken to its table, and the table is saved with the rest of the settings.</summary>
public record ParseSnipeItOfficeNetworksCommand(string? Text) : IRequest<SnipeItOfficeNetworkPaste>;

public class ParseSnipeItOfficeNetworksCommandValidator : AbstractValidator<ParseSnipeItOfficeNetworksCommand>
{
    /// <summary>53 lines of the script's table is about 3 KB; this leaves room for any paste a person makes.</summary>
    public const int MaxTextLength = 200_000;

    public ParseSnipeItOfficeNetworksCommandValidator() => RuleFor(c => c.Text).MaximumLength(MaxTextLength);
}

public class ParseSnipeItOfficeNetworksCommandHandler : IRequestHandler<ParseSnipeItOfficeNetworksCommand, SnipeItOfficeNetworkPaste>
{
    public Task<SnipeItOfficeNetworkPaste> Handle(ParseSnipeItOfficeNetworksCommand request, CancellationToken cancellationToken) =>
        Task.FromResult(SnipeItOfficeNetworkParser.Parse(request.Text));
}
