using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.DeviceInvestigations;

/// <summary>The webhook is never returned: <see cref="HasSlackWebhook"/> stands in for it, as every secret in settings does.</summary>
public record DeviceInvestigationSettingsDto(
    bool Enabled, bool HasSlackWebhook, string? ConsoleBaseUrl, bool ScheduleMemoryTest = false, bool InstallDeviceUpdates = true,
    bool RepairSystemFiles = true, bool ReinstallWindows = true, bool InstallMakerBios = false, bool HasCveAlertWebhook = false);

/// <param name="Status">"WaitingForLog" or "Reported".</param>
/// <param name="Step">The repair ladder's step this investigation took (<see cref="DeviceRepairLadder.Steps"/>), or null when it took none.</param>
/// <param name="NextStep">What Kintsugi tries next if the device keeps crashing; null when nothing is left.</param>
public record DeviceInvestigationDto(
    Guid Id,
    DateTimeOffset OpenedUtc,
    string Why,
    string Status,
    DateTimeOffset? ReportedUtc,
    string? LikelyCause,
    string? Report,
    bool WrittenByAi,
    DateTimeOffset? AlertedUtc,
    string? AlertError,
    int Rung = 0,
    string? Step = null,
    string? NextStep = null,
    int StepCount = 0,
    bool Escalated = false,
    string? EscalatedBecause = null,
    int Attempt = 1,
    string? StepOutcome = null,
    string? StepDetail = null,
    int MaxAttempts = 0)
{
    public static DeviceInvestigationDto From(DeviceInvestigation i) => new(
        i.Id, i.OpenedUtc, i.Why, i.ReportedUtc is null ? "WaitingForLog" : "Reported", i.ReportedUtc, i.LikelyCause, i.Report,
        i.WrittenByAi, i.AlertedUtc, i.AlertError,
        i.Rung, DeviceRepairLadder.StepAt(i.Rung)?.Name, i.Escalated || i.Rung == 0 ? null : DeviceRepairLadder.StepAt(i.Rung + 1)?.Name,
        DeviceRepairLadder.Steps.Count, i.Escalated, i.EscalatedBecause, i.Attempt, i.StepOutcome, i.StepDetail, DeviceRepairLadder.MaxAttempts);
}

public record GetDeviceInvestigationSettingsQuery : IRequest<DeviceInvestigationSettingsDto>;

/// <param name="SlackWebhookUrl">Blank keeps the stored one.</param>
/// <param name="ScheduleMemoryTest">Absent from an older client's body, which then means off (the default).</param>
/// <param name="RepairSystemFiles">Absent from an older client's body, which then means on (the default), as for the updates.</param>
/// <param name="InstallMakerBios">Absent from an older client's body, which then means off (the default).</param>
/// <param name="CveAlertWebhookUrl">Blank keeps the stored one. Absent from an older client's body, which then keeps it too.</param>
public record UpdateDeviceInvestigationSettingsCommand(
    bool Enabled, string? SlackWebhookUrl, string? ConsoleBaseUrl, bool ClearSlackWebhook, bool ScheduleMemoryTest = false, bool InstallDeviceUpdates = true,
    bool RepairSystemFiles = true, bool ReinstallWindows = true, bool InstallMakerBios = false, string? CveAlertWebhookUrl = null,
    bool ClearCveAlertWebhook = false)
    : IRequest<DeviceInvestigationSettingsDto>;

/// <summary>Posts a test message to the stored webhook, so it is known to work before a device needs it.</summary>
/// <param name="CveAlert">Test the CVE alert's webhook instead, which is the main one when no other is saved.</param>
public record SendTestDeviceInvestigationAlertCommand(bool CveAlert = false) : IRequest;

public class DeviceInvestigationSettingsHandlers :
    IRequestHandler<GetDeviceInvestigationSettingsQuery, DeviceInvestigationSettingsDto>,
    IRequestHandler<UpdateDeviceInvestigationSettingsCommand, DeviceInvestigationSettingsDto>,
    IRequestHandler<SendTestDeviceInvestigationAlertCommand>
{
    private readonly IDeviceInvestigationRepository _repository;
    private readonly IChatWebhookClient _chat;
    private readonly IUnitOfWork _unitOfWork;

    public DeviceInvestigationSettingsHandlers(IDeviceInvestigationRepository repository, IChatWebhookClient chat, IUnitOfWork unitOfWork)
    {
        _repository = repository;
        _chat = chat;
        _unitOfWork = unitOfWork;
    }

    public async Task<DeviceInvestigationSettingsDto> Handle(GetDeviceInvestigationSettingsQuery request, CancellationToken cancellationToken) =>
        ToDto(await _repository.GetSettingsAsync(cancellationToken));

    public async Task<DeviceInvestigationSettingsDto> Handle(UpdateDeviceInvestigationSettingsCommand request, CancellationToken cancellationToken)
    {
        var settings = await _repository.GetSettingsAsync(cancellationToken);
        if (settings is null)
        {
            settings = DeviceInvestigationSettings.Create(
                request.Enabled, request.SlackWebhookUrl, request.ConsoleBaseUrl, request.ScheduleMemoryTest, request.InstallDeviceUpdates,
                request.RepairSystemFiles, request.ReinstallWindows, request.InstallMakerBios, request.CveAlertWebhookUrl);
            await _repository.AddSettingsAsync(settings, cancellationToken);
        }
        else
        {
            settings.Update(
                request.Enabled, request.SlackWebhookUrl, request.ConsoleBaseUrl, request.ClearSlackWebhook, request.ScheduleMemoryTest, request.InstallDeviceUpdates,
                request.RepairSystemFiles, request.ReinstallWindows, request.InstallMakerBios, request.CveAlertWebhookUrl, request.ClearCveAlertWebhook);
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return ToDto(settings);
    }

    public async Task Handle(SendTestDeviceInvestigationAlertCommand request, CancellationToken cancellationToken)
    {
        var settings = await _repository.GetSettingsAsync(cancellationToken);
        var url = (request.CveAlert ? settings?.CveAlertWebhookUrl ?? settings?.SlackWebhookUrl : settings?.SlackWebhookUrl)
            ?? throw new ConflictException("Save a Slack webhook first.");
        try
        {
            await _chat.PostAsync(
                url,
                request.CveAlert
                    ? "Kintsugi test: alerts about new exploited CVEs that may affect this fleet will arrive in this channel."
                    : "Kintsugi test: reports on unstable devices will arrive in this channel.",
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ExternalServiceException)
        {
            throw new ExternalServiceException($"The webhook did not accept the message: {ex.Message}");
        }
    }

    private static DeviceInvestigationSettingsDto ToDto(DeviceInvestigationSettings? s) =>
        new(s?.Enabled ?? false, s?.SlackWebhookUrl is not null, s?.ConsoleBaseUrl, s?.ScheduleMemoryTest ?? false, s?.InstallDeviceUpdates ?? true,
            s?.RepairSystemFiles ?? true, s?.ReinstallWindows ?? true, s?.InstallMakerBios ?? false, s?.CveAlertWebhookUrl is not null);
}
