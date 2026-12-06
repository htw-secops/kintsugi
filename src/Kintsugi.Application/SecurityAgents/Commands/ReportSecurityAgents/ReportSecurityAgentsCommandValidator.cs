using System.Text.Json;
using System.Text.RegularExpressions;
using FluentValidation;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.SecurityAgents.Commands.ReportSecurityAgents;

public partial class ReportSecurityAgentsCommandValidator : AbstractValidator<ReportSecurityAgentsCommand>
{
    public const int MaxAgents = 20;

    public static readonly IReadOnlyDictionary<string, SecurityAgentStatus> WireNames = new Dictionary<string, SecurityAgentStatus>
    {
        ["ok"] = SecurityAgentStatus.Ok,
        ["stopped"] = SecurityAgentStatus.Stopped,
        ["missing"] = SecurityAgentStatus.Missing,
        ["degraded"] = SecurityAgentStatus.Degraded,
        ["unknown"] = SecurityAgentStatus.Unknown,
    };

    /// <summary>A closed list, so an agent cannot put free text on the screen by choosing its reason.</summary>
    public static readonly IReadOnlySet<string> Reasons = new HashSet<string>
    {
        "access_denied", "timeout", "not_found", "parse_error", "unsupported_platform",
    };

    // A Falcon customer id: 32 hex, a dash, 2 hex. The agent never reads it; this refuses it if one is sent anyway.
    [GeneratedRegex("[0-9a-fA-F]{32}-[0-9a-fA-F]{2}")]
    private static partial Regex CustomerIdShape();

    [GeneratedRegex("^[a-z][a-z0-9_]{1,39}$")]
    private static partial Regex ProviderShape();

    [GeneratedRegex(@"^[A-Za-z0-9._:\-]+$")]
    private static partial Regex DeviceIdShape();

    public ReportSecurityAgentsCommandValidator()
    {
        RuleFor(x => x.SerialNumber).NotEmpty().MaximumLength(128);
        RuleFor(x => x.Agents).Cascade(CascadeMode.Stop).NotNull().Must(a => a.Count <= MaxAgents)
            .WithMessage($"At most {MaxAgents} security agents in one report.");
        RuleForEach(x => x.Agents).ChildRules(a =>
        {
            a.RuleFor(x => x.Provider).Must(p => p is not null && ProviderShape().IsMatch(p)).WithMessage("A provider id is lower-case letters, digits and underscores.");
            a.RuleFor(x => x.Status).Must(s => s is not null && WireNames.ContainsKey(s)).WithMessage("Unknown security agent status.");
            a.RuleFor(x => x.StatusReason).Must(r => r is null || Reasons.Contains(r)).WithMessage("Unknown status reason.");
            a.RuleFor(x => x.Version).MaximumLength(HostSecurityAgent.MaxVersionLength)
                .Must(v => v is null || !CustomerIdShape().IsMatch(v)).WithMessage("The version looks like a customer id.");
            a.RuleFor(x => x.DeviceId).MaximumLength(HostSecurityAgent.MaxDeviceIdLength)
                .Must(d => d is null || (DeviceIdShape().IsMatch(d) && !CustomerIdShape().IsMatch(d)))
                .WithMessage("A device id is letters, digits and . _ : - only, and is never a customer id.");
            a.RuleFor(x => x.CheckedAt).Must(t => t <= DateTimeOffset.UtcNow.AddDays(1)).WithMessage("The check time is in the future.");
            a.RuleFor(x => x.Detail).Must(DetailIsSmallAndSafe).WithMessage("Detail must be a small JSON object that holds no customer id.");
        });
        // Twice would make the unique (host, provider) index fail the whole report.
        RuleFor(x => x.Agents).Must(a => a.Select(x => x.Provider?.ToLowerInvariant()).Distinct().Count() == a.Count)
            .When(x => x.Agents is not null).WithMessage("A provider appears twice in one report.");
    }

    private static bool DetailIsSmallAndSafe(JsonElement? detail)
    {
        if (detail is null || detail.Value.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        var raw = detail.Value.GetRawText();
        return detail.Value.ValueKind == JsonValueKind.Object && raw.Length <= HostSecurityAgent.MaxDetailLength && !CustomerIdShape().IsMatch(raw);
    }
}
