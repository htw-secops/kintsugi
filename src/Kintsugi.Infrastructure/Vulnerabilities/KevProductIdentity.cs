using System.Text.RegularExpressions;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Infrastructure.Vulnerabilities;

/// <summary>Reporting identities only. These aliases cannot confirm mappings or authorise updates.
/// Reject unresolved reviewer resets, arbitrary prefixes, channels and lookalike product names.</summary>
public static partial class KevProductIdentity
{
    [GeneratedRegex(@"\Amozilla firefox \((?:x64|x86|arm64) [a-z]{2,3}(?:-[a-z]{2,4})?\)\z", RegexOptions.CultureInvariant)]
    private static partial Regex LocalisedFirefox();

    public static KevProduct? Resolve(CpeSubjectKind kind, string subject, CpeMapping? mapping)
    {
        if (mapping is { ReconfirmationPending: true } or { Status: CpeMappingStatus.NotApplicable }) return null;
        if (mapping is { Status: CpeMappingStatus.Confirmed, IsAssessable: false }) return null;
        if (mapping is { IsAssessable: true })
            return new(mapping.Part, mapping.Vendor!, mapping.Product!);
        if (kind == CpeSubjectKind.OperatingSystem)
            return subject == "macos" ? new("o", "apple", "macos") : null;

        return subject switch
        {
            "google chrome" => new("a", "google", "chrome"),
            "microsoft edge" => new("a", "microsoft", "edge_chromium"),
            "mozilla firefox" => new("a", "mozilla", "firefox"),
            "adobe acrobat (64-bit)" or "adobe acrobat" => new("a", "adobe", "acrobat"),
            "adobe acrobat reader" or "adobe acrobat reader dc" => new("a", "adobe", "acrobat_reader_dc"),
            _ when LocalisedFirefox().IsMatch(subject) => new("a", "mozilla", "firefox"),
            _ => null
        };
    }
}
