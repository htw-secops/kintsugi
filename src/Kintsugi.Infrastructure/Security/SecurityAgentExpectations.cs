using Microsoft.Extensions.Configuration;
using System.Text.RegularExpressions;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Infrastructure.Security;

/// <summary>
/// Reads <c>SecurityAgents:Expected:&lt;platform&gt;</c> (a list of provider ids; platform is Windows, macOS or
/// Linux). Today every platform expects CrowdStrike Falcon, which is the default when nothing is configured.
/// An empty list switches the check off for that platform.
/// </summary>
public partial class SecurityAgentExpectations : ISecurityAgentExpectations
{
    private static readonly string[] Default = ["crowdstrike_falcon"];
    private readonly IConfiguration _configuration;

    public SecurityAgentExpectations(IConfiguration configuration)
    {
        _configuration = configuration;
    }

    public IReadOnlyList<string> ExpectedFor(string platform)
    {
        var section = _configuration.GetSection($"SecurityAgents:Expected:{platform}");
        if (!section.Exists())
        {
            return platform is "Windows" or "macOS" or "Linux" ? Default : [];
        }

        return section.Get<string[]>() ?? [];
    }

    [GeneratedRegex("^[a-z][a-z0-9_]{1,39}$")]
    private static partial Regex ProviderId();

    /// <summary>
    /// Reads <c>SecurityAgents:Providers</c>: a list of <c>{ Id, Checks: [{ Kind, Value }] }</c>. A definition is
    /// kept only if it holds exactly those keys, a well-formed id, and at least one check of a known read-only
    /// kind. A <c>Command</c> key (or any other) drops the whole definition: configuration can never make an agent
    /// run anything.
    /// </summary>
    public IReadOnlyList<SecurityProviderDefinition> Definitions()
    {
        var result = new List<SecurityProviderDefinition>();
        foreach (var provider in _configuration.GetSection("SecurityAgents:Providers").GetChildren())
        {
            var id = provider["Id"];
            var checks = provider.GetSection("Checks").GetChildren().ToList();
            var onlyKnownKeys = provider.GetChildren().All(c => c.Key is "Id" or "Checks")
                && checks.All(c => c.GetChildren().All(k => k.Key is "Kind" or "Value"));
            if (!onlyKnownKeys || id is null || !ProviderId().IsMatch(id) || checks.Count is 0 or > 10)
            {
                continue;
            }

            var parsed = checks.Select(c => new SecurityProviderCheck(c["Kind"] ?? "", c["Value"] ?? "")).ToList();
            if (parsed.All(c => SecurityProviderCheck.Kinds.Contains(c.Kind) && c.Value.Length is > 0 and <= 260))
            {
                result.Add(new SecurityProviderDefinition(id, parsed));
            }
        }

        return result;
    }
}
