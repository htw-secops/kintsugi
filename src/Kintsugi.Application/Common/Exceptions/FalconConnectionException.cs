namespace Kintsugi.Application.Common.Exceptions;

/// <summary>A Falcon call that did not work: refused (HTTP status), redirected, unreachable, or answered with something that is
/// not JSON. Only these count as a failed pass and appear in the "cannot reach CrowdStrike" alert; "no installer at the pinned
/// version" or "larger than the limit" are plain <see cref="ExternalServiceException"/>s about a working connection.</summary>
public sealed class FalconConnectionException : ExternalServiceException
{
    public FalconConnectionException(string message) : base(message)
    {
    }
}
