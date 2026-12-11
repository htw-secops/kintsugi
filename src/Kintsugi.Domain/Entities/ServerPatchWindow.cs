using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// A server's weekly maintenance window (IP-1130): it opens on <see cref="Day"/> at <see cref="Start"/>, wall-clock time
/// in <see cref="TimeZone"/>, and stays open for <see cref="Hours"/> hours.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why an IANA zone, and why here rather than in the agent.</b> Both servers this was built for are GCP VMs whose
/// clocks run on UTC, so "Sunday 22:00" in device local time (what restart quiet hours use) would land 10 or 11 hours off.
/// The zone is the admin's browser's when the window is saved, and the start is kept as wall-clock time in it, so a
/// daylight-saving change does not move the window: Sunday 22:00 Sydney is 12:00 UTC in winter and 11:00 UTC in summer.
/// </para>
/// <para>
/// <b>The length is elapsed time</b>, not wall-clock: a 2-hour window that spans the hour a clock skips or repeats is still
/// open for 2 hours. A start that falls in the hour a clock skips (02:30 on Sydney's first Sunday in October) opens at the
/// instant the clock would have read it, which is 03:30 by the new clock. A start in the hour a clock repeats (02:30 on
/// the first Sunday in April) opens at its first occurrence.
/// </para>
/// <para>
/// At least an hour, because agents check in hourly at a fixed minute: any window an hour long holds one check-in.
/// </para>
/// </remarks>
public sealed record ServerPatchWindow
{
    public const int MinHours = 1;

    /// <summary>A day. A longer weekly window is close to Anytime, which says so plainly.</summary>
    public const int MaxHours = 24;

    /// <summary>Longest zone name kept, matching its column. The longest IANA name is about 32.</summary>
    public const int MaxTimeZoneLength = 64;

    public DayOfWeek Day { get; }
    public TimeOnly Start { get; }
    public int Hours { get; }
    public string TimeZone { get; }

    public ServerPatchWindow(DayOfWeek day, TimeOnly start, int hours, string timeZone)
    {
        if (!Enum.IsDefined(day))
        {
            throw new DomainException("The window's day is not a day of the week.");
        }

        if (hours is < MinHours or > MaxHours)
        {
            throw new DomainException($"The window is {MinHours} to {MaxHours} hours long.");
        }

        if (start.Second != 0 || start.Millisecond != 0)
        {
            throw new DomainException("The window starts on a whole minute.");
        }

        var zone = timeZone?.Trim();
        if (string.IsNullOrEmpty(zone) || zone.Length > MaxTimeZoneLength || !TimeZoneInfo.TryFindSystemTimeZoneById(zone, out _))
        {
            throw new DomainException("The window's time zone is not one this server knows.");
        }

        Day = day;
        Start = start;
        Hours = hours;
        TimeZone = zone;
    }

    /// <summary>The window, or null where the constructor would refuse it.</summary>
    public static ServerPatchWindow? TryCreate(DayOfWeek day, TimeOnly start, int hours, string timeZone)
    {
        try
        {
            return new ServerPatchWindow(day, start, hours, timeZone);
        }
        catch (DomainException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether <paramref name="now"/> is inside the window. Each opening in the last eight days of the zone's calendar is
    /// turned into an instant and checked, which covers a window that runs past midnight into the next day, and the week
    /// boundary (Sunday 23:00 for 3 hours is still open at Monday 01:00).
    /// </summary>
    public bool Contains(DateTimeOffset now)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(TimeZone);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);

        for (var back = 0; back <= 7; back++)
        {
            var date = today.AddDays(-back);
            if (date.DayOfWeek != Day)
            {
                continue;
            }

            var opens = Instant(date.ToDateTime(Start, DateTimeKind.Unspecified), zone);
            if (now >= opens && now < opens.AddHours(Hours))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The instant a wall-clock time in <paramref name="zone"/> names. See the remarks for the two DST cases.</summary>
    internal static DateTimeOffset Instant(DateTime wall, TimeZoneInfo zone)
    {
        TimeSpan offset;
        if (zone.IsAmbiguousTime(wall))
        {
            // The larger offset is the earlier instant: the first time the clock reads this.
            offset = zone.GetAmbiguousTimeOffsets(wall).Max();
        }
        else if (zone.IsInvalidTime(wall))
        {
            // Skipped by the clock. The offset in force just before the jump gives the instant the clock would have read it.
            offset = zone.GetUtcOffset(wall.AddHours(-3));
        }
        else
        {
            offset = zone.GetUtcOffset(wall);
        }

        return new DateTimeOffset(wall.Ticks - offset.Ticks, TimeSpan.Zero);
    }
}
