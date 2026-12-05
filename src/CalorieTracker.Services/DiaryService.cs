using CalorieTracker.Domain.Calculations;
using CalorieTracker.Domain.Enums;
using CalorieTracker.Domain.Models;
using CalorieTracker.Domain.Repositories;

namespace CalorieTracker.Services;

public interface IBarcodeScannerService
{
    Task StartAsync(string containerElementId, Func<string, Task> onBarcodeDetected);
    Task StopAsync();
}

public interface IFileDownloadService
{
    Task DownloadBytesAsync(string fileName, string contentType, byte[] bytes);
}

public interface IThemeService
{
    Task ApplyThemeAsync(CalorieTracker.Domain.Enums.ThemeMode theme, CalorieTracker.Domain.Enums.ColorScheme scheme);
}

public sealed record AppUpdateCheckResult(bool UpdateAvailable, bool IsSupported, string Message);

public interface IAppUpdateService
{
    event Action? UpdateAvailableChanged;
    bool IsUpdateAvailable { get; }
    Task StartWatchingAsync();
    Task<AppUpdateCheckResult> CheckForUpdateAsync();
    Task ApplyUpdateAsync();
}

public sealed class AppLayoutState
{
    public bool ShowFoodsInBottomNav { get; private set; } = true;
    public NavButtonPlacement SettingsButtonPlacement { get; private set; } = NavButtonPlacement.TopLeft;
    public NavButtonPlacement CalendarButtonPlacement { get; private set; } = NavButtonPlacement.TopRight;
    public PageTitleAlignment PageTitleAlignment { get; private set; } = PageTitleAlignment.Left;
    public BottomNavIconSize BottomNavIconSize { get; private set; } = BottomNavIconSize.Default;
    public TextScale TextScale { get; private set; } = TextScale.Default;
    public bool HighContrast { get; private set; }
    public bool ReduceMotion { get; private set; }
    public SeasonalThemeMode SeasonalThemeMode { get; private set; } = SeasonalThemeMode.Off;
    public SeasonalTheme ManualSeasonalTheme { get; private set; } = SeasonalTheme.Christmas;
    public DiaryQuickAddStyle DiaryQuickAddStyle { get; private set; } = DiaryQuickAddStyle.FloatingButton;
    public bool ShowFoodImages { get; private set; }
    public bool PendingOpenCalendar { get; private set; }

    public SeasonalTheme ActiveSeasonalTheme =>
        SeasonalThemeResolver.Resolve(SeasonalThemeMode, ManualSeasonalTheme, DateOnly.FromDateTime(DateTime.Today));

    public string ActiveSeasonalCssKey => SeasonalThemeResolver.ToCssKey(ActiveSeasonalTheme);

    public int BottomNavItemCount =>
        2
        + (ShowFoodsInBottomNav ? 1 : 0)
        + (SettingsButtonPlacement == NavButtonPlacement.BottomMenu ? 1 : 0)
        + (CalendarButtonPlacement == NavButtonPlacement.BottomMenu ? 1 : 0);

    public int BottomNavIconPixels => BottomNavIconSize switch
    {
        BottomNavIconSize.Small => 16,
        BottomNavIconSize.Large => 26,
        _ => 20
    };

    public string BottomNavSizeClass => BottomNavIconSize switch
    {
        BottomNavIconSize.Small => "ct-nav-size-sm",
        BottomNavIconSize.Large => "ct-nav-size-lg",
        _ => string.Empty
    };

    public string TextScaleKey => TextScale switch
    {
        TextScale.Large => "large",
        TextScale.ExtraLarge => "xlarge",
        _ => "default"
    };

    public event Action? Changed;
    public event Action? OpenCalendarRequested;

    public void SetShowFoodsInBottomNav(bool show)
    {
        if (ShowFoodsInBottomNav == show) return;
        ShowFoodsInBottomNav = show;
        Changed?.Invoke();
    }

    public void ApplyFromProfile(UserProfile profile)
    {
        profile.NormalizeNavigationLayout();
        var changed = ShowFoodsInBottomNav != profile.ShowFoodsInBottomNav
            || SettingsButtonPlacement != profile.SettingsButtonPlacement
            || CalendarButtonPlacement != profile.CalendarButtonPlacement
            || PageTitleAlignment != profile.PageTitleAlignment
            || BottomNavIconSize != profile.BottomNavIconSize
            || TextScale != profile.TextScale
            || HighContrast != profile.HighContrast
            || ReduceMotion != profile.ReduceMotion
            || SeasonalThemeMode != profile.SeasonalThemeMode
            || ManualSeasonalTheme != profile.ManualSeasonalTheme
            || DiaryQuickAddStyle != profile.DiaryQuickAddStyle
            || ShowFoodImages != profile.ShowFoodImages;
        if (!changed) return;

        ShowFoodsInBottomNav = profile.ShowFoodsInBottomNav;
        SettingsButtonPlacement = profile.SettingsButtonPlacement;
        CalendarButtonPlacement = profile.CalendarButtonPlacement;
        PageTitleAlignment = profile.PageTitleAlignment;
        BottomNavIconSize = profile.BottomNavIconSize;
        TextScale = profile.TextScale;
        HighContrast = profile.HighContrast;
        ReduceMotion = profile.ReduceMotion;
        SeasonalThemeMode = profile.SeasonalThemeMode;
        ManualSeasonalTheme = profile.ManualSeasonalTheme;
        DiaryQuickAddStyle = profile.DiaryQuickAddStyle;
        ShowFoodImages = profile.ShowFoodImages;
        Changed?.Invoke();
    }

    public void RequestOpenCalendar()
    {
        PendingOpenCalendar = true;
        OpenCalendarRequested?.Invoke();
    }

    public bool ConsumePendingOpenCalendar()
    {
        if (!PendingOpenCalendar) return false;
        PendingOpenCalendar = false;
        return true;
    }
}

public sealed class DiaryService
{
    private readonly IFoodLogRepository _logRepo;
    private readonly IBodyMeasurementRepository _bodyRepo;
    private readonly IUserProfileRepository _profileRepo;
    private readonly IPersonalSyncService? _syncService;

    public DiaryService(
        IFoodLogRepository logRepo,
        IBodyMeasurementRepository bodyRepo,
        IUserProfileRepository profileRepo,
        IPersonalSyncService? syncService = null)
    {
        _logRepo = logRepo;
        _bodyRepo = bodyRepo;
        _profileRepo = profileRepo;
        _syncService = syncService;
    }

    public static NutrientProfile SumNutrients(IEnumerable<FoodLogEntry> entries)
    {
        var total = NutrientProfile.Zero;
        foreach (var entry in entries)
        {
            total = total.Add(entry.Nutrients);
        }
        return total;
    }

    public static string FormatEntryServing(FoodLogEntry entry)
    {
        if (entry.IsQuickCalorieEntry)
            return "Quick calories";

        var servings = entry.Servings > 0 ? Math.Round(entry.Servings, 2) : 1.0;
        var servingsText = Math.Abs(servings - 1.0) < 0.005
            ? "1 serving"
            : $"{servings:0.##} servings";

        if (entry.QuantityGrams <= 0)
            return servingsText;

        return $"{servingsText} ({entry.QuantityGrams:0.#}{entry.UnitLabel})";
    }

    public async Task<FoodLogEntry> LogFoodItemAsync(
        DateOnly date,
        Guid mealSlotId,
        FoodItem item,
        double grams,
        string? servingLabel = null,
        string? unit = null,
        double? servings = null,
        CancellationToken ct = default)
    {
        var normalizedUnit = FoodItem.NormalizeUnit(unit ?? item.MeasurementUnit);
        var roundedGrams = Math.Round(grams, 1);
        var nutrients = item.NutrientsForGrams(grams);
        var entry = new FoodLogEntry
        {
            Id = Guid.NewGuid(),
            Date = date,
            MealSlotId = mealSlotId,
            FoodItemId = item.Id,
            NameSnapshot = item.Name,
            BrandSnapshot = item.Brand,
            QuantityGrams = roundedGrams,
            Servings = servings is > 0 ? Math.Round(servings.Value, 2) : (item.ServingSizeG > 0 ? Math.Round(grams / item.ServingSizeG, 2) : 1),
            ServingLabel = servingLabel ?? $"{roundedGrams:0.#}{normalizedUnit}",
            MeasurementUnit = normalizedUnit,
            CaloriesKcal = nutrients.CaloriesKcal,
            FatG = nutrients.FatG,
            SaturatedFatG = nutrients.SaturatedFatG,
            CarbsG = nutrients.CarbsG,
            SugarsG = nutrients.SugarsG,
            FibreG = nutrients.FibreG,
            ProteinG = nutrients.ProteinG,
            SaltG = nutrients.SaltG,
            LoggedAtUtc = DateTime.UtcNow
        };

        await _logRepo.SaveAsync(entry, ct);
        _syncService?.RequestBackgroundSync();
        return entry;
    }

    public async Task<FoodLogEntry> LogMealAsync(
        DateOnly date,
        Guid mealSlotId,
        Meal meal,
        double servings = 1,
        CancellationToken ct = default)
    {
        var perServing = meal.PerServingNutrients;
        var nutrients = perServing.Scale(servings);
        var totalGrams = meal.Ingredients.Sum(i => i.QuantityGrams) / (meal.DefaultServings > 0 ? meal.DefaultServings : 1) * servings;

        var entry = new FoodLogEntry
        {
            Id = Guid.NewGuid(),
            Date = date,
            MealSlotId = mealSlotId,
            MealId = meal.Id,
            NameSnapshot = meal.Name,
            BrandSnapshot = "Saved Meal",
            QuantityGrams = Math.Round(totalGrams, 1),
            Servings = Math.Round(servings, 2),
            ServingLabel = servings == 1 ? "1 serving" : $"{servings:0.##} servings",
            CaloriesKcal = nutrients.CaloriesKcal,
            FatG = nutrients.FatG,
            SaturatedFatG = nutrients.SaturatedFatG,
            CarbsG = nutrients.CarbsG,
            SugarsG = nutrients.SugarsG,
            FibreG = nutrients.FibreG,
            ProteinG = nutrients.ProteinG,
            SaltG = nutrients.SaltG,
            LoggedAtUtc = DateTime.UtcNow
        };

        await _logRepo.SaveAsync(entry, ct);
        _syncService?.RequestBackgroundSync();
        return entry;
    }

    public async Task<FoodLogEntry> LogQuickCaloriesAsync(
        DateOnly date,
        Guid mealSlotId,
        double calories,
        string? label = null,
        CancellationToken ct = default)
    {
        if (calories <= 0)
            throw new ArgumentOutOfRangeException(nameof(calories), "Calories must be positive.");

        var name = string.IsNullOrWhiteSpace(label) ? "Quick Calories" : label.Trim();
        var entry = BuildQuickCalorieEntry(date, mealSlotId, Math.Round(calories, 1), name);

        await _logRepo.SaveAsync(entry, ct);
        _syncService?.RequestBackgroundSync();
        return entry;
    }

    public async Task<BodyMeasurement> SaveBodyMeasurementAsync(BodyMeasurement measurement, CancellationToken ct = default)
    {
        var profile = await _profileRepo.GetOrCreateAsync(ct);

        var effectiveHeight = measurement.HeightCm ?? profile.HeightCm;
        measurement.HeightCm = effectiveHeight;
        measurement.ComputedBmi = BodyMetricsCalculator.CalculateBmi(measurement.WeightKg, effectiveHeight);
        measurement.ComputedBodyFatPercent = BodyMetricsCalculator.CalculateUsNavyBodyFat(
            profile.BiologicalSex,
            effectiveHeight,
            measurement.NeckCm,
            measurement.WaistCm,
            measurement.HipCm);

        if (measurement.HeightCm.HasValue && measurement.HeightCm != profile.HeightCm)
        {
            profile.HeightCm = measurement.HeightCm;
            await _profileRepo.SaveAsync(profile, ct);
        }

        await _bodyRepo.SaveAsync(measurement, ct);
        _syncService?.RequestBackgroundSync();
        return measurement;
    }

    public async Task<FoodLogEntry> UpdateEntryQuantityAsync(
        FoodLogEntry entry,
        double newGrams,
        Guid newMealSlotId,
        DateOnly? newDate = null,
        string? newUnit = null,
        double? newServings = null,
        string? newServingLabel = null,
        CancellationToken ct = default)
    {
        if (newGrams <= 0) return entry;

        if (newDate.HasValue)
            entry.Date = newDate.Value;
        entry.MealSlotId = newMealSlotId;

        ApplyScaledQuantity(entry, entry, newGrams, newUnit, newServings, newServingLabel);

        await _logRepo.SaveAsync(entry, ct);
        _syncService?.RequestBackgroundSync();
        return entry;
    }

    public async Task<FoodLogEntry> DuplicateEntryAsync(
        FoodLogEntry source,
        DateOnly targetDate,
        Guid targetMealSlotId,
        double targetGrams,
        string? targetUnit = null,
        double? targetServings = null,
        string? targetServingLabel = null,
        CancellationToken ct = default)
    {
        var effectiveGrams = targetGrams > 0 ? targetGrams : (source.QuantityGrams > 0 ? source.QuantityGrams : 100);
        var copy = new FoodLogEntry
        {
            Id = Guid.NewGuid(),
            Date = targetDate,
            MealSlotId = targetMealSlotId,
            FoodItemId = source.FoodItemId,
            MealId = source.MealId,
            NameSnapshot = source.NameSnapshot,
            BrandSnapshot = source.BrandSnapshot,
            LoggedAtUtc = DateTime.UtcNow
        };

        ApplyScaledQuantity(copy, source, effectiveGrams, targetUnit, targetServings, targetServingLabel);

        await _logRepo.SaveAsync(copy, ct);
        _syncService?.RequestBackgroundSync();
        return copy;
    }

    public async Task<FoodLogEntry> UpdateQuickCaloriesAsync(
        FoodLogEntry entry,
        double newCalories,
        string? newLabel,
        Guid newMealSlotId,
        DateOnly? newDate = null,
        CancellationToken ct = default)
    {
        if (newCalories <= 0) return entry;

        if (newDate.HasValue)
            entry.Date = newDate.Value;
        entry.MealSlotId = newMealSlotId;
        entry.NameSnapshot = string.IsNullOrWhiteSpace(newLabel) ? "Quick Calories" : newLabel.Trim();
        entry.CaloriesKcal = Math.Round(newCalories, 1);
        entry.QuantityGrams = 0;
        entry.Servings = 1;
        entry.ServingLabel = "Quick calories";

        await _logRepo.SaveAsync(entry, ct);
        _syncService?.RequestBackgroundSync();
        return entry;
    }

    public async Task<FoodLogEntry> DuplicateQuickCaloriesAsync(
        FoodLogEntry source,
        DateOnly targetDate,
        Guid targetMealSlotId,
        double targetCalories,
        string? targetLabel = null,
        CancellationToken ct = default)
    {
        var effectiveCalories = targetCalories > 0 ? Math.Round(targetCalories, 1) : source.CaloriesKcal;
        var effectiveName = string.IsNullOrWhiteSpace(targetLabel)
            ? (string.IsNullOrWhiteSpace(source.NameSnapshot) ? "Quick Calories" : source.NameSnapshot)
            : targetLabel.Trim();

        var copy = BuildQuickCalorieEntry(targetDate, targetMealSlotId, effectiveCalories, effectiveName);

        await _logRepo.SaveAsync(copy, ct);
        _syncService?.RequestBackgroundSync();
        return copy;
    }

    private static FoodLogEntry BuildQuickCalorieEntry(DateOnly date, Guid mealSlotId, double calories, string name) => new()
    {
        Id = Guid.NewGuid(),
        Date = date,
        MealSlotId = mealSlotId,
        FoodItemId = null,
        MealId = null,
        NameSnapshot = name,
        BrandSnapshot = null,
        QuantityGrams = 0,
        Servings = 1,
        ServingLabel = "Quick calories",
        MeasurementUnit = "g",
        CaloriesKcal = calories,
        FatG = 0,
        SaturatedFatG = 0,
        CarbsG = 0,
        SugarsG = 0,
        FibreG = 0,
        ProteinG = 0,
        SaltG = 0,
        LoggedAtUtc = DateTime.UtcNow
    };

    private static void ApplyScaledQuantity(
        FoodLogEntry target,
        FoodLogEntry source,
        double targetGrams,
        string? targetUnit,
        double? targetServings = null,
        string? targetServingLabel = null)
    {
        var normalizedUnit = FoodItem.NormalizeUnit(targetUnit ?? source.MeasurementUnit);
        var unitChanged = !string.Equals(source.UnitLabel, normalizedUnit, StringComparison.OrdinalIgnoreCase);
        var quantityChanged = source.QuantityGrams > 0 && Math.Abs(targetGrams - source.QuantityGrams) >= 0.05;
        var resolvedServings = targetServings is > 0
            ? Math.Round(targetServings.Value, 2)
            : (quantityChanged ? Math.Round(source.Servings * (targetGrams / source.QuantityGrams), 2) : source.Servings);
        var servingsChanged = Math.Abs(resolvedServings - source.Servings) >= 0.005;

        double ratio;
        if (source.QuantityGrams > 0)
            ratio = quantityChanged ? targetGrams / source.QuantityGrams : 1.0;
        else if (source.Servings > 0 && servingsChanged)
            ratio = resolvedServings / source.Servings;
        else
            ratio = 1.0;

        var scaled = Math.Abs(ratio - 1.0) >= 0.0001 ? source.Nutrients.Scale(ratio) : source.Nutrients;
        var roundedGrams = Math.Round(targetGrams, 1);

        target.QuantityGrams = roundedGrams;
        target.Servings = resolvedServings;
        target.MeasurementUnit = normalizedUnit;
        target.ServingLabel = (quantityChanged || unitChanged || servingsChanged)
            ? (!string.IsNullOrWhiteSpace(targetServingLabel) ? targetServingLabel : $"{roundedGrams:0.#}{normalizedUnit}")
            : source.ServingLabel;
        target.CaloriesKcal = scaled.CaloriesKcal;
        target.FatG = scaled.FatG;
        target.SaturatedFatG = scaled.SaturatedFatG;
        target.CarbsG = scaled.CarbsG;
        target.SugarsG = scaled.SugarsG;
        target.FibreG = scaled.FibreG;
        target.ProteinG = scaled.ProteinG;
        target.SaltG = scaled.SaltG;
    }

    public async Task<int> CopyEntriesFromDateAsync(
        DateOnly sourceDate,
        DateOnly targetDate,
        Guid? onlySlotId = null,
        CancellationToken ct = default,
        Guid? targetSlotId = null)
    {
        var sourceEntries = await _logRepo.GetByDateAsync(sourceDate, ct);
        if (onlySlotId.HasValue)
            sourceEntries = sourceEntries.Where(e => e.MealSlotId == onlySlotId.Value).ToList();

        foreach (var src in sourceEntries)
        {
            var copy = new FoodLogEntry
            {
                Id = Guid.NewGuid(),
                Date = targetDate,
                MealSlotId = targetSlotId ?? src.MealSlotId,
                FoodItemId = src.FoodItemId,
                MealId = src.MealId,
                NameSnapshot = src.NameSnapshot,
                BrandSnapshot = src.BrandSnapshot,
                QuantityGrams = src.QuantityGrams,
                Servings = src.Servings,
                ServingLabel = src.ServingLabel,
                MeasurementUnit = src.UnitLabel,
                CaloriesKcal = src.CaloriesKcal,
                FatG = src.FatG,
                SaturatedFatG = src.SaturatedFatG,
                CarbsG = src.CarbsG,
                SugarsG = src.SugarsG,
                FibreG = src.FibreG,
                ProteinG = src.ProteinG,
                SaltG = src.SaltG,
                LoggedAtUtc = DateTime.UtcNow
            };
            await _logRepo.SaveAsync(copy, ct);
        }

        if (sourceEntries.Count > 0)
            _syncService?.RequestBackgroundSync();

        return sourceEntries.Count;
    }
}
