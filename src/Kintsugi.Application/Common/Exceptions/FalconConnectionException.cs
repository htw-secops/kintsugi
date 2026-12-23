namespace Kintsugi.Application.Common.Exceptions;

/// <summary>Why a Falcon call failed, in the few groups that change what a person should do. Lives only for the pass: no column.</summary>
public enum FalconFailureKind
{
    /// <summary>400 or 401: the API client ID or secret was not accepted.</summary>
    Auth,

    /// <summary>403: the client is known but lacks a scope.</summary>
    Permission,

    RateLimit,

    /// <summary>5xx: a problem on CrowdStrike's side.</summary>
    Server,

    /// <summary>The request never got an answer.</summary>
    Network,

    /// <summary>301, 302, 307 or 308: the wrong cloud region.</summary>
    Redirect,

    Other,
}

/// <summary>A Falcon call that did not work: refused (HTTP status), redirected, unreachable, or answered with something that is not
/// JSON. Only these count as a failed pass or appear in the "cannot reach CrowdStrike" alert; "no installer at the pinned
/// version" or "larger than the limit" are plain <see cref="ExternalServiceException"/>s about a working connection.</summary>
public sealed class FalconConnectionException : ExternalServiceException
{
    public FalconConnectionException(string message, FalconFailureKind kind = FalconFailureKind.Other) : base(message)
    {
        Kind = kind;
    }

    public FalconFailureKind Kind { get; }
}
