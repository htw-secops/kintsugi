namespace Kintsugi.Application.Common.Interfaces;

/// <summary>Which security agent providers a host of a platform must have. Server configuration, not something
/// an agent can set for itself.</summary>
public interface ISecurityAgentExpectations
{
    /// <param name="platform">A <c>PlatformBucket</c> value (Windows, macOS, Linux).</param>
    IReadOnlyList<string> ExpectedFor(string platform);
}
