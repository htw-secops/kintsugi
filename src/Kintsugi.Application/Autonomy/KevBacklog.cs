using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.Autonomy;

public record KevBacklogPoint(
    int DevicesOpen, int WithinTarget, int Overdue, int DueWithin24Hours, int OverdueNotSeen7Days,
    string? TopCveId, int TopCveDevices);

/// <summary>One serial, one deadline from the earliest still-open native detection.</summary>
public static class KevBacklog
{
    public static readonly TimeSpan Target = TimeSpan.FromHours(48);
    public static readonly TimeSpan Warning = TimeSpan.FromHours(24);
    public static readonly TimeSpan Offline = TimeSpan.FromDays(7);

    public static KevBacklogPoint Compute(KevReading reading, DateTimeOffset now)
    {
        var devices = reading.Managed().GroupBy(f => f.Serial);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        int open = 0, overdue = 0, dueSoon = 0, notSeen = 0;
        foreach (var device in devices)
        {
            open++;
            var age = now - device.Min(f => f.FoundAt);
            if (age > Target)
            {
                overdue++;
                if (device.All(f => f.LastSeenUtc == null || now - f.LastSeenUtc >= Offline)) notSeen++;
            }
            else if (age >= Warning) dueSoon++;

            foreach (var finding in device)
                counts[finding.Cve] = counts.GetValueOrDefault(finding.Cve) + 1;
        }
        var top = counts.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal).FirstOrDefault();
        return new KevBacklogPoint(open, open - overdue, overdue, dueSoon, notSeen, top.Key, top.Value);
    }
}
