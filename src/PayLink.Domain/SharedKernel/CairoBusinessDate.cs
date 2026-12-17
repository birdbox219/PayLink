namespace PayLink.Domain.SharedKernel;

/// <summary>DST-aware Africa/Cairo civil date and day-boundary helper.</summary>
public static class CairoBusinessDate
{
    private static readonly Lazy<TimeZoneInfo> CairoTimeZone = new(ResolveCairoTimeZone);

    public static TimeZoneInfo TimeZone => CairoTimeZone.Value;

    public static DateOnly FromUtc(DateTimeOffset utcInstant)
    {
        var cairoTime = TimeZoneInfo.ConvertTime(utcInstant.ToUniversalTime(), TimeZone);
        return DateOnly.FromDateTime(cairoTime.DateTime);
    }

    public static (DateTimeOffset StartUtc, DateTimeOffset EndUtc) GetDayBoundsUtc(DateOnly cairoDate)
    {
        var startLocal = cairoDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        var endLocal = cairoDate.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);

        // A DST transition can skip local midnight.
        while (TimeZone.IsInvalidTime(startLocal)) startLocal = startLocal.AddMinutes(1);
        while (TimeZone.IsInvalidTime(endLocal)) endLocal = endLocal.AddMinutes(1);
        var startUtc = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(startLocal, TimeZone), TimeSpan.Zero);
        var endUtc = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(endLocal, TimeZone), TimeSpan.Zero);
        return (startUtc, endUtc);
    }

    private static TimeZoneInfo ResolveCairoTimeZone()
    {
        foreach (var id in new[] { "Africa/Cairo", "Egypt Standard Time" })
        {
            if (TimeZoneInfo.TryFindSystemTimeZoneById(id, out var tz))
                return tz;
        }

        throw new TimeZoneNotFoundException("Could not resolve Africa/Cairo time zone.");
    }
}
