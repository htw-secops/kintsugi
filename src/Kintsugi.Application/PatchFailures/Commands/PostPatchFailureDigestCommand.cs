using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.PatchFailures.Queries.GetPatchFailures;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.PatchFailures.Commands;

/// <summary>Posts the daily Failed Updates digest to the device-investigation webhook when one is due
/// (<see cref="PatchFailureDigest"/>).</summary>
public record PostPatchFailureDigestCommand : IRequest<PatchFailureDigestOutcome>;

/// <param name="Posted">Whether a post went out.</param>
/// <param name="RefusedBy">The exception type name when the webhook did not accept it; never the message, which can carry the address.</param>
public record PatchFailureDigestOutcome(bool Posted, string? RefusedBy = null);

public class PostPatchFailureDigestCommandHandler : IRequestHandler<PostPatchFailureDigestCommand, PatchFailureDigestOutcome>
{
    private readonly IDeviceInvestigationRepository _settings;
    private readonly ISender _sender;
    private readonly IChatWebhookClient _chat;
    private readonly IUnitOfWork _unitOfWork;
    private readonly TimeProvider _time;

    public PostPatchFailureDigestCommandHandler(
        IDeviceInvestigationRepository settings, ISender sender, IChatWebhookClient chat, IUnitOfWork unitOfWork, TimeProvider time)
    {
        _settings = settings;
        _sender = sender;
        _chat = chat;
        _unitOfWork = unitOfWork;
        _time = time;
    }

    public async Task<PatchFailureDigestOutcome> Handle(PostPatchFailureDigestCommand request, CancellationToken cancellationToken)
    {
        // No webhook, no post. Whether investigations are Enabled is irrelevant: the webhook is just where Shane reads.
        var settings = await _settings.GetSettingsAsync(cancellationToken);
        if (settings?.SlackWebhookUrl is not { } webhook)
        {
            return new PatchFailureDigestOutcome(false);
        }

        var now = _time.GetUtcNow();
        var rows = await _sender.Send(new GetPatchFailuresQuery(), cancellationToken);
        var digest = PatchFailureDigest.Analyse(
            rows.Where(r => r.Resolution == PatchFailureResolution.Outstanding).ToList(), now, settings.FailureDigestPostedUtc, settings.ConsoleBaseUrl);
        if (digest.Text is null || !PatchFailureDigest.IsDue(now, settings.FailureDigestPostedUtc, digest.AnyNew, digest.AnyRows))
        {
            return new PatchFailureDigestOutcome(false);
        }

        try
        {
            await _chat.PostAsync(webhook, digest.Text, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Not stamped, so the next pass tries again; the service's loop is hourly, which is the retry limit.
            // Only the exception's type goes back: its message can carry the webhook address.
            return new PatchFailureDigestOutcome(false, ex.GetType().Name);
        }

        settings.MarkFailureDigestPosted(now);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return new PatchFailureDigestOutcome(true);
    }
}
