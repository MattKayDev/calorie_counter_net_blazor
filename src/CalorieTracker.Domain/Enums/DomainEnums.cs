namespace CalorieTracker.Domain.Enums;

public enum UnitSystem
{
    Metric = 0,
    UkImperial = 1,
    UsImperial = 2
}

public enum BiologicalSex
{
    Unspecified = 0,
    Male = 1,
    Female = 2
}

public enum FoodSource
{
    Custom = 0,
    OpenFoodFacts = 1
}

public enum ActivityLevel
{
    Sedentary = 0,     // 1.2
    Light = 1,         // 1.375
    Moderate = 2,      // 1.55
    Active = 3,        // 1.725
    VeryActive = 4     // 1.9
}

public enum ThemeMode
{
    Light = 0,
    Dark = 1
}

public enum ColorScheme
{
    RoyalBlue = 0,
    Green = 1,
    Purple = 2,
    Orange = 3,
    Red = 4,
    Teal = 5,
    Rose = 6,
    Indigo = 7
}

public enum CalorieSummaryStyle
{
    Standard = 0,
    Compact = 1,
    Minimal = 2
}

public enum NavButtonPlacement
{
    TopLeft = 0,
    TopRight = 1,
    BottomMenu = 2,
    Hidden = 3
}

public enum PageTitleAlignment
{
    Left = 0,
    Center = 1
}

public enum BottomNavIconSize
{
    Small = 0,
    Default = 1,
    Large = 2
}

public enum TextScale
{
    Default = 0,
    Large = 1,
    ExtraLarge = 2
}

public enum SeasonalThemeMode
{
    Off = 0,
    SeasonsOnly = 1,
    AllSeasonal = 2,
    Manual = 3
}

public enum SeasonalTheme
{
    None = 0,
    Spring = 1,
    Summer = 2,
    Autumn = 3,
    Winter = 4,
    NewYear = 5,
    Valentines = 6,
    Easter = 7,
    Halloween = 8,
    Christmas = 9
}

public enum DiaryQuickAddStyle
{
    FloatingButton = 0,
    InlineSearch = 1,
    Both = 2
}
