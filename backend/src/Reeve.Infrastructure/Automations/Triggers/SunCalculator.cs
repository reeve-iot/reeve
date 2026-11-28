namespace Reeve.Infrastructure.Automations.Triggers;

public static class SunCalculator
{
    private const double Deg2Rad = Math.PI / 180.0;
    private const double Rad2Deg = 180.0 / Math.PI;

    public static (DateTimeOffset Sunrise, DateTimeOffset Sunset) Calculate(DateTimeOffset date, double latitude, double longitude)
    {
        var utcDate = date.UtcDateTime;
        var dayOfYear = utcDate.DayOfYear;

        var zenith = 90.833;

        var gamma = 2 * Math.PI / 365 * (dayOfYear - 1 + (utcDate.Hour - 12) / 24.0);

        var eqtime = 229.18 * (0.000075 + 0.001868 * Math.Cos(gamma) - 0.032077 * Math.Sin(gamma)
                     - 0.014615 * Math.Cos(2 * gamma) - 0.040849 * Math.Sin(2 * gamma));

        var decl = 0.006918 - 0.399912 * Math.Cos(gamma) + 0.070257 * Math.Sin(gamma)
                   - 0.006758 * Math.Cos(2 * gamma) + 0.000907 * Math.Sin(2 * gamma)
                   - 0.002697 * Math.Cos(3 * gamma) + 0.00148 * Math.Sin(3 * gamma);

        var cosHa = (Math.Cos(zenith * Deg2Rad) / (Math.Cos(latitude * Deg2Rad) * Math.Cos(decl))
                     - Math.Tan(latitude * Deg2Rad) * Math.Tan(decl));

        if (cosHa > 1)
            return (DateTimeOffset.MaxValue, DateTimeOffset.MaxValue);
        if (cosHa < -1)
            return (DateTimeOffset.MinValue, DateTimeOffset.MinValue);

        var ha = Math.Acos(cosHa) * Rad2Deg;

        var sunriseMinutes = 720 - 4 * (longitude + ha) - eqtime;
        var sunsetMinutes = 720 - 4 * (longitude - ha) - eqtime;

        var sunrise = utcDate.Date.AddMinutes(sunriseMinutes);
        var sunset = utcDate.Date.AddMinutes(sunsetMinutes);

        return (new DateTimeOffset(sunrise, TimeSpan.Zero), new DateTimeOffset(sunset, TimeSpan.Zero));
    }
}
