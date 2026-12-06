namespace Kintsugi.Domain.Enums;

/// <summary>
/// Where one attempt to install a missing security agent stands. Stored by name, so a value can be added but never
/// renamed. On the wire (and in the audit trail) these are the lower-case words <c>queued</c>, <c>prechecks_failed</c>,
/// <c>installing</c>, <c>installed</c>, <c>verified</c> and <c>failed</c>.
/// </summary>
public enum SecurityInstallStatus
{
    Queued,
    PrechecksFailed,
    Installing,
    Installed,
    Verified,
    Failed,
}
