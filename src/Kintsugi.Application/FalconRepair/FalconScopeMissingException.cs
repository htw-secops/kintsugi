using Kintsugi.Application.Common.Exceptions;

namespace Kintsugi.Application.FalconRepair;

/// <summary>Falcon answered 403 to a repair-route call: the API client lacks a scope. <see cref="Scope"/> names it as the
/// Falcon console does, so the message can tell Shane exactly what to grant.</summary>
public class FalconScopeMissingException : FalconRepairFatalException
{
    public const string Marker = "lacks the Falcon scope";

    public FalconScopeMissingException(string scope)
        : base($"Falcon refused: the API client {Marker} \"{scope}\". Grant it in the Falcon console (Support and resources, API clients and keys) and try again; nothing else was changed.")
    {
        Scope = scope;
    }

    public string Scope { get; }
}

/// <summary>A Falcon failure that retrying will not fix, so a route still in <c>Requested</c> fails and cleans up rather than trying again
/// every two minutes while its temporary policy may already be live.</summary>
public class FalconRepairFatalException : ExternalServiceException
{
    public FalconRepairFatalException(string message) : base(message)
    {
    }
}

/// <summary>Falcon's precedence list is not what the route needs it to be: not in precedence order, or not as the route set it. Nothing was
/// reordered when the first is the case; the second is cleaned up by failing the route.</summary>
public class FalconPrecedenceException : FalconRepairFatalException
{
    public FalconPrecedenceException(string message) : base(message)
    {
    }
}
