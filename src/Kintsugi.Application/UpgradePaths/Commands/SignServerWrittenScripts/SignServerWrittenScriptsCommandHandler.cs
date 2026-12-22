using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.ScriptApproval;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.UpgradePaths.Commands.SignServerWrittenScripts;

public class SignServerWrittenScriptsCommandHandler
    : IRequestHandler<SignServerWrittenScriptsCommand, SignServerWrittenScriptsResult>
{
    private readonly IUpgradePathRepository _upgradePathRepository;
    private readonly IServerWrittenScriptRepository _serverWrittenScripts;
    private readonly IArtifactSigningService _artifactSigningService;
    private readonly IScriptApprovalPublisher _approvalPublisher;
    private readonly IUnitOfWork _unitOfWork;

    public SignServerWrittenScriptsCommandHandler(
        IUpgradePathRepository upgradePathRepository, IServerWrittenScriptRepository serverWrittenScripts,
        IArtifactSigningService artifactSigningService, IScriptApprovalPublisher approvalPublisher, IUnitOfWork unitOfWork)
    {
        _upgradePathRepository = upgradePathRepository;
        _serverWrittenScripts = serverWrittenScripts;
        _artifactSigningService = artifactSigningService;
        _approvalPublisher = approvalPublisher;
        _unitOfWork = unitOfWork;
    }

    public async Task<SignServerWrittenScriptsResult> Handle(
        SignServerWrittenScriptsCommand request, CancellationToken cancellationToken)
    {
        var known = new HashSet<string>(
            await _serverWrittenScripts.GetHashesAsync(cancellationToken), StringComparer.OrdinalIgnoreCase);
        var signed = new List<(RecognizedPackageManager Manager, string Platform, string Script, string Signature)>();
        var notes = new List<string>();

        foreach (var manager in PackageManagerCatalog.All)
        {
            var platform = PlatformBucket.ForPackageManager(manager.Name);
            var current = manager.BuildScript();
            var currentHash = ScriptContentHash.Of(current);

            // Recorded before anything else, so the next build knows this text was the server's own.
            if (known.Add(currentHash))
            {
                await _serverWrittenScripts.AddAsync(ServerWrittenScript.Record(currentHash, platform), cancellationToken);
            }

            var behind = (await _upgradePathRepository.GetScriptUpgradePathsAsync(platform, cancellationToken))
                .Where(r => r.Script is not null && r.ScriptSignature is not null
                    && !string.Equals(r.Script, current, StringComparison.Ordinal))
                .ToList();
            if (behind.Count == 0)
            {
                continue;
            }

            var edited = behind.Where(r => !known.Contains(ScriptContentHash.Of(r.Script!))).ToList();
            if (edited.Count > 0)
            {
                notes.Add($"{platform}: {edited.Count} application(s) run a signed script this server never wrote, "
                    + "so a person edited it; it waits for Take and Sign on Upgrade Scripts");
            }

            var ours = behind.Except(edited).ToList();
            if (ours.Count == 0)
            {
                continue;
            }

            // The same two checks a person's Sign runs (SignUpgradePathScriptCommandHandler). The tests hold every
            // server-written script to both, so a refusal here means a build shipped one that fails them.
            var language = ScriptLanguages.For(platform);
            if (await ScriptSyntaxCheck.FindProblemAsync(current, language, cancellationToken) is { } incomplete)
            {
                notes.Add($"{platform}: this build's script was not signed: {incomplete}");
                continue;
            }

            var download = ScriptDownloadCheck.Analyze(current, language, platform);
            if (download.Verification == DownloadVerification.Unverified)
            {
                notes.Add($"{platform}: this build's script was not signed: {download.Reason}");
                continue;
            }

            if (ScriptPackedPayloadCheck.Analyze(current, language) is { } packed)
            {
                notes.Add($"{platform}: this build's script was not signed: {packed}");
                continue;
            }

            var signature = _artifactSigningService.Sign(current)!;
            foreach (var row in ours)
            {
                row.TakeServerWrittenScript(current);
                row.SignScript(signature);
            }

            // Rows a report or a Take already gave this text, unsigned, join the signature as on a person's Sign.
            foreach (var row in await _upgradePathRepository.GetUnsignedRowsWithScriptAsync(current, cancellationToken))
            {
                row.SignScript(signature);
            }

            signed.Add((manager, platform, current, signature));
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);

        // After the save, as on a person's Sign: the approval repository records decisions already made, and a
        // publish that fails is a note, never a reason to undo the signature.
        foreach (var (manager, platform, script, signature) in signed)
        {
            await _approvalPublisher.PublishAsync(
                new ScriptApprovalSubmission(
                    ScriptContentHash.Of(script),
                    platform,
                    ScriptLanguages.For(platform),
                    script,
                    manager.Name,
                    null,
                    _artifactSigningService.GetPublicKeyFingerprint(),
                    _artifactSigningService.GetPublicKeyPem(),
                    signature,
                    request.SignedBy,
                    DateTimeOffset.UtcNow),
                cancellationToken);
        }

        return new SignServerWrittenScriptsResult(signed.Select(s => s.Platform).ToList(), notes);
    }
}
