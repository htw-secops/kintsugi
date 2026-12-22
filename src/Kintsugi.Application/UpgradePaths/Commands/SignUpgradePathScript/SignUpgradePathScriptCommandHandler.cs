using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.ScriptApproval;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Application.UpgradePaths.Commands.SignUpgradePathScript;

public class SignUpgradePathScriptCommandHandler : IRequestHandler<SignUpgradePathScriptCommand, UpgradePathResultDto>
{
    private readonly IUpgradePathRepository _upgradePathRepository;
    private readonly IArtifactSigningService _artifactSigningService;
    private readonly IUpgradePathResearchClient _researchClient;
    private readonly IScriptApprovalPublisher _approvalPublisher;
    private readonly IPatchFailureRepository _patchFailureRepository;
    private readonly IUnitOfWork _unitOfWork;

    public SignUpgradePathScriptCommandHandler(
        IUpgradePathRepository upgradePathRepository, IArtifactSigningService artifactSigningService,
        IUpgradePathResearchClient researchClient, IScriptApprovalPublisher approvalPublisher,
        IPatchFailureRepository patchFailureRepository, IUnitOfWork unitOfWork)
    {
        _upgradePathRepository = upgradePathRepository;
        _artifactSigningService = artifactSigningService;
        _researchClient = researchClient;
        _approvalPublisher = approvalPublisher;
        _patchFailureRepository = patchFailureRepository;
        _unitOfWork = unitOfWork;
    }

    public async Task<UpgradePathResultDto> Handle(SignUpgradePathScriptCommand request, CancellationToken cancellationToken)
    {
        // No hash, no signature. There is deliberately no fallback to "sign whatever is stored": that
        // fallback is exactly the bug this parameter exists to close (see the check below), and a
        // client old enough not to send one is a client whose review cannot be tied to any bytes.
        if (string.IsNullOrWhiteSpace(request.ExpectedScriptSha256))
        {
            throw new DomainException(
                "A signature must name the script that was reviewed: expectedScriptSha256 is required. Reload the page and try again.");
        }

        var existing = await _upgradePathRepository.GetAsync(request.ApplicationName, request.Platform, cancellationToken)
            ?? throw new NotFoundException($"No upgrade path found for '{request.ApplicationName}' on '{request.Platform}'.");

        // A drafted repair is signed by making it the stored script and then signing *that*, through
        // every check below unchanged — the hash is compared with the draft's text, the download check
        // reads the draft. Promoting first rather than branching each check is what keeps it one path.
        // Nothing is saved until the end, so a check that refuses leaves the draft and the signed
        // script exactly where they were. A 409 when the draft has gone: it was signed or replaced
        // since the screen showed it, which is the same kind of race the hash check answers.
        if (request.SignCandidate)
        {
            if (existing.CandidateScript is null)
            {
                throw new ConflictException(
                    $"There is no drafted repair waiting for '{request.ApplicationName}' on '{request.Platform}' - it was signed "
                    + "or replaced after it was shown to you. Nothing was signed. Reload the page.");
            }

            existing.PromoteCandidate();
        }

        if (existing.Script is null)
        {
            throw new DomainException($"'{request.ApplicationName}' on '{request.Platform}' has no script to sign.");
        }

        // The review is bound to bytes, not to a row. Between the panel showing a script and the
        // reviewer pressing Sign, another administrator can save over it or "Send to AI" can replace
        // it — and the row's (application, platform) key still matches, so without this the
        // signature would vouch for a script nobody on this screen read. The client hashes exactly the
        // text it displayed (instructions_panel_bloc.dart), and the comparison is over the same UTF-8
        // bytes Sign and the approval corpus use, so a line-ending-only or invisible-character change
        // is a mismatch too. A conflict rather than a 400: the request was right when it was made.
        var storedHash = ScriptContentHash.Of(existing.Script);
        if (!string.Equals(storedHash, request.ExpectedScriptSha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new ConflictException(
                $"The stored script for '{request.ApplicationName}' on '{request.Platform}' is not the one you reviewed - " +
                "it was changed after it was shown to you (another save, or an AI run). Nothing was signed. " +
                "Reopen the row and review the current script.");
        }

        // A script cut off mid-statement is not signed either. The hash above proves the reviewer saw these
        // bytes, not that they are whole, and five truncated AI drafts were signed on 2026-12-01 because
        // nothing else looked. See ScriptSyntaxCheck.
        if (await ScriptSyntaxCheck.FindProblemAsync(existing.Script, ScriptLanguages.For(existing.Platform), cancellationToken) is { } incomplete)
        {
            throw new DomainException(incomplete);
        }

        // A script that downloads something, runs it and never checks it is not signed here: once signed
        // it runs as root or SYSTEM on every host. Applied only where this server's human signs, to the
        // text just confirmed above; rows that are already signed are not re-checked, and adopting a
        // script somebody else approved upstream is a different path (AdoptApprovedScript). The heuristic
        // is conservative and says what to add — see ScriptDownloadCheck for its blind spots.
        var download = ScriptDownloadCheck.Analyze(existing.Script, ScriptLanguages.For(existing.Platform), existing.Platform);
        if (download.Verification == DownloadVerification.Unverified)
        {
            throw new DomainException(download.Reason!);
        }

        // A script that carries a packed payload is blocked by antivirus before it runs (IP-1337).
        if (ScriptPackedPayloadCheck.Analyze(existing.Script, ScriptLanguages.For(existing.Platform)) is { } packed)
        {
            throw new DomainException(packed);
        }

        // Signed here, right before the save that makes this signature reachable by an agent at
        // all, over exactly what's already persisted — never over unsaved editor content — so a
        // signature only ever vouches for what a later read (and so a later execution) will see.
        var signature = _artifactSigningService.Sign(existing.Script)!;
        existing.SignScript(signature);

        // Every package-manager script is byte-for-byte identical across every row of its manager,
        // the manager's own included (see RecognizedPackageManager.BuildScript) — a human reviewing
        // and signing it here is
        // vouching for that exact content, not for this one application specifically, so every other
        // already-resolved row sharing it becomes trusted immediately too, rather than only
        // self-healing the next time each one happens to get rescanned or re-registered.
        var siblingRows = await _upgradePathRepository.GetUnsignedRowsWithScriptAsync(existing.Script, cancellationToken);
        foreach (var sibling in siblingRows.Where(row => row.Id != existing.Id))
        {
            sibling.SignScript(signature);
        }

        // Sign is also the first moment the Applications page's Status/Latest columns can stop
        // showing "Review And Sign" — so run the freshly-signed script's own --update-version mode
        // right here, the same way "Check for Updates" does, instead of leaving LatestVersion at
        // whatever (possibly nothing) it was before review. Best-effort: CheckScriptVersionAsync
        // returns null on any failure, which just leaves LatestVersion unset for now.
        if (!string.IsNullOrWhiteSpace(existing.ApplicationIdentifier))
        {
            var latestVersion = await _researchClient.CheckScriptVersionAsync(
                existing.Script, signature, existing.Platform,existing.ApplicationName, existing.ApplicationIdentifier, cancellationToken);
            existing.UpdateDiscoveredLatestVersion(latestVersion);
        }

        // A repair signed from the Failed Updates screen clears the failures it addresses, in the
        // same save as the signature — so the queue and the script can never disagree about whether
        // a fix landed.
        //
        // Three things about the scope. It is keyed on the *path*, (application, platform), not on
        // the one row the operator had open: a script is stored per path and not per host, so a
        // signature replacing a broken script replaces it for every machine that was failing on it,
        // and clearing one row would leave the queue asserting the others are still broken by a
        // script that no longer exists. It happens on **sign** and not on save, because an unsigned
        // script is one no agent will run — saving a fix and stopping there leaves the failure
        // entirely live, and the row should say so. And it only ever runs when the caller passed an
        // id, so signing from the Applications screen still clears nothing: that is an ordinary
        // review, which says nothing about whether anything was repaired.
        //
        // Nothing here claims the fix *worked*. The next patch cycle decides that, and a repair that
        // did not take is reported again and reopens the row with its original count and
        // first-failed date intact (see PatchFailure.Reopen).
        var clearedFailures = 0;
        if (request.PatchFailureId is not null || request.SignCandidate)
        {
            var outstanding = await _patchFailureRepository.GetOutstandingForPathAsync(
                existing.ApplicationName, existing.Platform, cancellationToken);

            foreach (var failure in outstanding)
            {
                failure.Resolve(PatchFailureResolution.ScriptRepaired);
            }

            clearedFailures = outstanding.Count;
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);

        // Published *after* the save, deliberately. The approval repository is a record of decisions
        // this server has already made, so the local signature must be durable before anything is
        // proposed — the reverse order could open a pull request for an approval that a failed save
        // then threw away, and a merged record of an approval nobody made is worse than a missing one.
        // PublishAsync reports its own failures rather than throwing, so nothing here can undo the
        // signing that already succeeded.
        var approval = await _approvalPublisher.PublishAsync(
            new ScriptApprovalSubmission(
                ScriptContentHash.Of(existing.Script),
                existing.Platform,
                ScriptLanguages.For(existing.Platform),
                existing.Script,
                existing.ApplicationName,
                existing.ApplicationIdentifier,
                _artifactSigningService.GetPublicKeyFingerprint(),
                _artifactSigningService.GetPublicKeyPem(),
                signature,
                request.SignedBy,
                DateTimeOffset.UtcNow),
            cancellationToken);

        return new UpgradePathResultDto(
            existing.ApplicationName, existing.Platform, existing.Status, existing.LatestVersion, existing.Method,
            existing.DownloadUrl, existing.Command, existing.Instructions, existing.SourceUrl, existing.Notes, existing.CheckedUtc, existing.Script,
            existing.ScriptSignature is not null,
            approval.Outcome,
            approval.PullRequestUrl,
            approval.Message,
            clearedFailures);
    }
}
