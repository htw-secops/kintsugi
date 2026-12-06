using MediatR;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.PatchingPolicy.Commands.UpdatePatchingPolicySettings;

public record UpdatePatchingPolicySettingsCommand(
    int IntervalValue,
    PatchingTimeUnit IntervalUnit,
    int DelayValue,
    PatchingTimeUnit DelayUnit,
    int MaxDelayCount,
    // Null clears each one. The admin UI always sends both (see patchingPolicyToJson in
    // web/lib/data/models/settings_mapper.dart),
    // so the defaults only spare the tests and any caller that predates the branding.
    string? OrganisationName = null,
    byte[]? OrganisationLogoPng = null,
    // Null or blank turns Windows feature upgrades off, like the branding: the admin UI sends it on every save (the
    // Appearance screen's write-back included), so leaving it out is the same as clearing it.
    string? WindowsTargetRelease = null,
    // Null leaves it as it is, unlike the fields above: a writer that predates it (or forgets it) must not hand Windows
    // Update back to Windows on every PC by saving a logo.
    bool? ManageWindowsUpdate = null,
    // Null leaves the clean-up as it is, for the same reason: a writer that predates it must not switch a fleet's
    // clean-up off, or reset what it may delete, by saving a logo.
    WindowsDiskCleanupDto? WindowsDiskCleanup = null) : IRequest<PatchingPolicySettingsDto>;
