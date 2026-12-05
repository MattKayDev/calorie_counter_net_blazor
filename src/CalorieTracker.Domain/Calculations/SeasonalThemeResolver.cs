using CalorieTracker.Domain.Enums;

namespace CalorieTracker.Domain.Calculations;

public static class SeasonalThemeResolver
{
    public static SeasonalTheme Resolve(SeasonalThemeMode mode, SeasonalTheme manualTheme, DateOnly today)
    {
        return mode switch
        {
            SeasonalThemeMode.Off => SeasonalTheme.None,
            SeasonalThemeMode.Manual => manualTheme,
            SeasonalThemeMode.SeasonsOnly => ResolveSeason(today),
            SeasonalThemeMode.AllSeasonal => ResolveHolidayOrSeason(today),
            _ => SeasonalTheme.None
        };
    }

    public static SeasonalTheme ResolveSeason(DateOnly date) => date.Month switch
    {
        3 or 4 or 5 => SeasonalTheme.Spring,
        6 or 7 or 8 => SeasonalTheme.Summer,
        9 or 10 or 11 => SeasonalTheme.Autumn,
        _ => SeasonalTheme.Winter
    };

    public static SeasonalTheme ResolveHolidayOrSeason(DateOnly date)
    {
        // New Year's: Dec 30 – Jan 5
        if ((date.Month == 12 && date.Day >= 30) || (date.Month == 1 && date.Day <= 5))
            return SeasonalTheme.NewYear;

        // Christmas: Dec 1 – Dec 29
        if (date.Month == 12 && date.Day <= 29)
            return SeasonalTheme.Christmas;

        // Valentine's: Feb 10 – Feb 16
        if (date.Month == 2 && date.Day >= 10 && date.Day <= 16)
            return SeasonalTheme.Valentines;

        // Easter: 7 days before through 3 days after Easter Sunday
        var easter = GetEasterSunday(date.Year);
        if (date >= easter.AddDays(-7) && date <= easter.AddDays(3))
            return SeasonalTheme.Easter;

        // Halloween: Oct 20 – Nov 1
        if ((date.Month == 10 && date.Day >= 20) || (date.Month == 11 && date.Day == 1))
            return SeasonalTheme.Halloween;

        return ResolveSeason(date);
    }

    /// <summary>
    /// Computes Gregorian Easter Sunday using the Anonymous Gregorian algorithm.
    /// </summary>
    public static DateOnly GetEasterSunday(int year)
    {
        var a = year % 19;
        var b = year / 100;
        var c = year % 100;
        var d = b / 4;
        var e = b % 4;
        var f = (b + 8) / 25;
        var g = (b - f + 1) / 3;
        var h = (19 * a + b - d - g + 15) % 30;
        var i = c / 4;
        var k = c % 4;
        var l = (32 + 2 * e + 2 * i - h - k) % 7;
        var m = (a + 11 * h + 22 * l) / 451;
        var month = (h + l - 7 * m + 114) / 31;
        var day = ((h + l - 7 * m + 114) % 31) + 1;
        return new DateOnly(year, month, day);
    }

    public static string ToCssKey(SeasonalTheme theme) => theme switch
    {
        SeasonalTheme.Spring => "spring",
        SeasonalTheme.Summer => "summer",
        SeasonalTheme.Autumn => "autumn",
        SeasonalTheme.Winter => "winter",
        SeasonalTheme.NewYear => "new-year",
        SeasonalTheme.Valentines => "valentines",
        SeasonalTheme.Easter => "easter",
        SeasonalTheme.Halloween => "halloween",
        SeasonalTheme.Christmas => "christmas",
        _ => string.Empty
    };

    public static string GetDisplayName(SeasonalTheme theme) => theme switch
    {
        SeasonalTheme.Spring => "Spring",
        SeasonalTheme.Summer => "Summer",
        SeasonalTheme.Autumn => "Autumn",
        SeasonalTheme.Winter => "Winter",
        SeasonalTheme.NewYear => "New Year's",
        SeasonalTheme.Valentines => "Valentine's",
        SeasonalTheme.Easter => "Easter",
        SeasonalTheme.Halloween => "Halloween",
        SeasonalTheme.Christmas => "Christmas",
        _ => "None"
    };
}
