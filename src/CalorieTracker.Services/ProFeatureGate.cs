using CalorieTracker.Domain.Enums;

namespace CalorieTracker.Services;

public enum ProFeature
{
    CloudSync = 0,
    AdaptiveCoaching = 1,
    DiarySharing = 2,
    PushReminders = 3,
    LongTermAnalytics = 4,
    CustomThemesAndLayout = 5
}

public sealed record ProFeatureInfo(
    ProFeature Feature,
    string Title,
    string ShortDescription);

/// <summary>
/// Centralized Free vs. Velocal Pro feature matrix.
/// Privacy, zero ads, local SQLite logging, barcode scanning, CSV/SQLite exports,
/// Light/Dark mode, and Accessibility options remain 100% Free forever.
/// </summary>
public static class ProFeatureGate
{
    public const string MonthlyPriceDisplay = "£2.99/month";
    public const string YearlyPriceDisplay = "£24.99/year";
    public const string YearlySavingsLabel = "Save 30%";

    public static bool IsPro(AccountTier tier) => tier == AccountTier.Pro;

    public static bool HasAccess(AccountTier tier, ProFeature feature) => IsPro(tier);

    /// <summary>
    /// Recent progress timeframes (up to 30 days) are Free; 90D and All-Time require Velocal Pro.
    /// </summary>
    public static bool CanUseAnalyticsPeriod(AccountTier tier, int days)
        => IsPro(tier) || (days > 0 && days <= 30);

    /// <summary>
    /// Default Royal Blue (with Light &amp; Dark mode) is Free; the 7 additional accent palettes require Velocal Pro.
    /// </summary>
    public static bool CanUseColorScheme(AccountTier tier, ColorScheme scheme)
        => IsPro(tier) || scheme == ColorScheme.RoyalBlue;

    public static ProFeatureInfo GetInfo(ProFeature feature) => feature switch
    {
        ProFeature.CloudSync => new(
            ProFeature.CloudSync,
            "Cross-Device Cloud Sync",
            "Automatically sync your diary, custom foods, meals, and body logs across your phone, tablet, and velocal.mattkaydev.com."),
        ProFeature.AdaptiveCoaching => new(
            ProFeature.AdaptiveCoaching,
            "Adaptive Weekly Coaching",
            "Automatically adjusts your daily calorie target from your real logged weight trend and average intake — no guesswork."),
        ProFeature.DiarySharing => new(
            ProFeature.DiarySharing,
            "Read-Only Diary Sharing",
            "Invite a coach, nutritionist, or partner to view your live daily diary with instant one-tap revoke."),
        ProFeature.PushReminders => new(
            ProFeature.PushReminders,
            "Daily Push Reminders",
            "Gentle background daily logging reminders so you never break your tracking streak."),
        ProFeature.LongTermAnalytics => new(
            ProFeature.LongTermAnalytics,
            "Full History Analytics (90D & All-Time)",
            "Zoom out across 90-day and All-Time weight and calorie charts to track long-term transformation."),
        ProFeature.CustomThemesAndLayout => new(
            ProFeature.CustomThemesAndLayout,
            "Custom Themes & Navigation Layout",
            "Unlock all 8 accent palettes, automatic Seasonal & Holiday themes, and customizable navigation button placement."),
        _ => new(
            ProFeature.CloudSync,
            "Velocal Pro",
            "Unlock Cloud Sync, Adaptive Weekly Coaching, Sharing, and Full Customization.")
    };
}
