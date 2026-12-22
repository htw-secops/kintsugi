using Kintsugi.Application.Common.Exceptions;

namespace Kintsugi.Application.FalconRepair;

/// <summary>Falcon answered 403 to a repair-route call: the API client lacks a scope. <see cref="Scope"/> names it as the
/// Falcon console does, so the message can tell Shane exactly what to grant.</summary>
public class FalconScopeMissingException : ExternalServiceException
{
    public const string Marker = "lacks the Falcon scope";

    public FalconScopeMissingException(string scope)
        : base($"Falcon refused: the API client {Marker} \"{scope}\". Grant it in the Falcon console (Support and resources, API clients and keys) and try again; nothing else was changed.")
    {
        Scope = scope;
    }

    public string Scope { get; }
}
