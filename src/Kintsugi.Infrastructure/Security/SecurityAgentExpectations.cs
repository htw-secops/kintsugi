using Microsoft.Extensions.Configuration;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Infrastructure.Security;

/// <summary>
/// Reads <c>SecurityAgents:Expected:&lt;platform&gt;</c> (a list of provider ids; platform is Windows, macOS or
/// Linux). Today every platform expects CrowdStrike Falcon, which is the default when nothing is configured.
/// An empty list switches the check off for that platform.
/// </summary>
public class SecurityAgentExpectations : ISecurityAgentExpectations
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
}
