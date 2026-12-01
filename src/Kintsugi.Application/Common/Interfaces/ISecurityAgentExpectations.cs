namespace Kintsugi.Application.Common.Interfaces;

/// <summary>Which security agent providers a host of a platform must have. Server configuration, not something
/// an agent can set for itself.</summary>
public interface ISecurityAgentExpectations
{
    /// <param name="platform">A <c>PlatformBucket</c> value (Windows, macOS, Linux).</param>
    IReadOnlyList<string> ExpectedFor(string platform);

    /// <summary>The providers defined in configuration rather than in agent code: read-only checks only.
    /// A definition that asks for anything else is left out, so no agent is ever told to run a command.</summary>
    IReadOnlyList<SecurityProviderDefinition> Definitions();
}

/// <param name="Id">A provider id such as <c>acme_edr</c>.</param>
public record SecurityProviderDefinition(string Id, IReadOnlyList<SecurityProviderCheck> Checks);

/// <param name="Kind"><c>service</c>, <c>registry</c> (Windows only), <c>path</c> or <c>process</c>.</param>
/// <param name="Value">The service name, registry key, file or directory path, or process name.</param>
public record SecurityProviderCheck(string Kind, string Value)
{
    public static readonly IReadOnlySet<string> Kinds = new HashSet<string> { "service", "registry", "path", "process" };
}
