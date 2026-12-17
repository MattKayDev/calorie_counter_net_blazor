using CalorieTracker.Data.Sqlite;
using CalorieTracker.Data.Sqlite.Repositories;
using CalorieTracker.Domain.Calculations;
using CalorieTracker.Domain.Enums;
using CalorieTracker.Domain.Models;
using CalorieTracker.Services;

namespace CalorieTracker.Tests;

public class BodyMetricsAndUnitsTests
{
    [Fact]
    public void CalculateBmi_ReturnsExpectedValueAndCategory()
    {
        var bmi = BodyMetricsCalculator.CalculateBmi(weightKg: 75, heightCm: 180);
        Assert.Equal(23.1, bmi);
        Assert.Equal("Healthy", BodyMetricsCalculator.GetBmiCategory(bmi));
    }

    [Fact]
    public void CalculateUsNavyBodyFat_MaleAndFemale_ReturnsRealisticPercentage()
    {
        var maleBf = BodyMetricsCalculator.CalculateUsNavyBodyFat(BiologicalSex.Male, heightCm: 180, neckCm: 38, waistCm: 85);
        Assert.NotNull(maleBf);
        Assert.InRange(maleBf!.Value, 12.0, 20.0);

        var femaleBf = BodyMetricsCalculator.CalculateUsNavyBodyFat(BiologicalSex.Female, heightCm: 165, neckCm: 33, waistCm: 72, hipCm: 96);
        Assert.NotNull(femaleBf);
        Assert.InRange(femaleBf!.Value, 20.0, 32.0);
    }

    [Fact]
    public void BodyMeasurement_PrefersManualBodyFatOverUsNavyEstimate()
    {
        var m = new BodyMeasurement
        {
            ManualBodyFatPercent = 18.4,
            ComputedBodyFatPercent = 16.9
        };
        Assert.Equal(18.4, m.EffectiveBodyFatPercent);
    }

    [Fact]
    public void UnitConverter_ConvertsAndFormatsMetricUkAndUs()
    {
        Assert.Equal("70.0 kg", UnitConverter.FormatWeight(70, UnitSystem.Metric));
        Assert.Equal("11 st 0.3 lb", UnitConverter.FormatWeight(70, UnitSystem.UkImperial));
        Assert.Equal("154.3 lbs", UnitConverter.FormatWeight(70, UnitSystem.UsImperial));
        Assert.Equal("5' 10.9\"", UnitConverter.FormatHeight(180, UnitSystem.UkImperial));
    }

    [Fact]
    public void UnitConverter_FormatsStorageSizesAcrossBytesKbMbAndGb()
    {
        Assert.Equal("—", UnitConverter.FormatStorageSize(null));
        Assert.Equal("512 B", UnitConverter.FormatStorageSize(512));
        Assert.Equal("36.0 KB", UnitConverter.FormatStorageSize(36 * 1024L));
        Assert.Equal("1.50 MB", UnitConverter.FormatStorageSize((long)(1.5 * 1024 * 1024)));
        Assert.Equal("2.50 GB", UnitConverter.FormatStorageSize((long)(2.5 * 1024 * 1024 * 1024)));
    }

    [Fact]
    public void AppInfo_ExposesValidFourPartVersion()
    {
        var version = AppInfo.Version;
        var parts = version.Split('.');
        Assert.Equal(4, parts.Length);
        Assert.All(parts, p => Assert.True(int.TryParse(p, out var n) && n >= 0));
        Assert.NotEqual("0.0.0.0", version);
        Assert.True(Version.TryParse(version, out _));
        Assert.Equal($"v{version}", AppInfo.DisplayVersion);
    }
}

public class SqliteRepositoryAndLookupTests
{
    private sealed class FakeOpenFoodFactsClient : IOpenFoodFactsClient
    {
        public int BarcodeCalls { get; private set; }
        public int SearchCalls { get; private set; }

        public Task<FoodItem?> GetByBarcodeAsync(string barcode, CancellationToken ct = default)
        {
            BarcodeCalls++;
            if (barcode == "5000159461122")
            {
                return Task.FromResult<FoodItem?>(new FoodItem
                {
                    Name = "Snickers Bar",
                    Brand = "Mars",
                    Barcode = barcode,
                    ExternalId = $"off:{barcode}",
                    Source = FoodSource.OpenFoodFacts,
                    ServingSizeG = 48,
                    ServingDescription = "1 bar (48g)",
                    CaloriesPer100G = 488,
                    ProteinPer100G = 8.6,
                    CarbsPer100G = 60.5,
                    SugarsPer100G = 51.8,
                    FatPer100G = 22.8,
                    SaturatedFatPer100G = 8.3,
                    SaltPer100G = 0.63
                });
            }
            return Task.FromResult<FoodItem?>(null);
        }

        public Task<List<FoodItem>> SearchByNameAsync(string query, int pageSize = 20, CancellationToken ct = default)
        {
            SearchCalls++;
            return Task.FromResult(new List<FoodItem>
            {
                new()
                {
                    Name = "Rolled Oats",
                    Brand = "Quaker",
                    Barcode = "5000108001234",
                    ExternalId = "off:5000108001234",
                    Source = FoodSource.OpenFoodFacts,
                    CaloriesPer100G = 374,
                    ProteinPer100G = 11.0,
                    CarbsPer100G = 60.0,
                    FatPer100G = 8.0
                }
            });
        }
    }

    [Fact]
    public async Task BarcodeLookup_ChecksLocalFirst_CachesApiResult_AndSkipsApiOnSecondScan()
    {
        using var personalEngine = new InMemoryPersonalSqliteEngine();
        using var foodsEngine = new InMemoryFoodsSqliteEngine();
        var foodsInit = new FoodsSqliteSchemaInitializer(foodsEngine, personalEngine);
        var foodRepo = new SqliteFoodItemRepository(foodsEngine, foodsInit);
        var fakeOff = new FakeOpenFoodFactsClient();
        var lookup = new FoodLookupService(foodRepo, fakeOff);

        // First scan: not in local DB -> calls API and saves locally
        var first = await lookup.LookupByBarcodeAsync("5000159461122");
        Assert.NotNull(first.Item);
        Assert.False(first.FoundLocally);
        Assert.Equal(1, fakeOff.BarcodeCalls);

        // Second scan: found in local SQLite -> zero additional API calls!
        var second = await lookup.LookupByBarcodeAsync("5000159461122");
        Assert.NotNull(second.Item);
        Assert.True(second.FoundLocally);
        Assert.Equal(1, fakeOff.BarcodeCalls);
        Assert.Equal(first.Item!.Id, second.Item!.Id);
    }

    [Fact]
    public async Task NameSearch_EnrichesLocalDbFromApi_WithoutDuplicates()
    {
        using var personalEngine = new InMemoryPersonalSqliteEngine();
        using var foodsEngine = new InMemoryFoodsSqliteEngine();
        var foodsInit = new FoodsSqliteSchemaInitializer(foodsEngine, personalEngine);
        var foodRepo = new SqliteFoodItemRepository(foodsEngine, foodsInit);
        var fakeOff = new FakeOpenFoodFactsClient();
        var lookup = new FoodLookupService(foodRepo, fakeOff);

        await foodRepo.UpsertAsync(new FoodItem
        {
            Name = "My Homemade Oats",
            Source = FoodSource.Custom,
            CaloriesPer100G = 350
        });

        var local = await lookup.SearchLocalAsync("Oats");
        Assert.Single(local);

        var merged = await lookup.EnrichFromApiAndMergeAsync("Oats", local);
        Assert.Equal(2, merged.Count);

        // Next local-only search now finds BOTH the custom food and the cached API food!
        var localAfter = await lookup.SearchLocalAsync("Oats");
        Assert.Equal(2, localAfter.Count);
    }

    [Fact]
    public async Task DiaryLogging_AndHistoricalDateTotals_WorkEndToEnd_WithStrictDbSeparation()
    {
        using var personalEngine = new InMemoryPersonalSqliteEngine();
        using var foodsEngine = new InMemoryFoodsSqliteEngine();
        var personalInit = new PersonalSqliteSchemaInitializer(personalEngine);
        var foodsInit = new FoodsSqliteSchemaInitializer(foodsEngine, personalEngine);

        var profileRepo = new SqliteUserProfileRepository(personalEngine, personalInit);
        var slotRepo = new SqliteMealSlotRepository(personalEngine, personalInit);
        var foodRepo = new SqliteFoodItemRepository(foodsEngine, foodsInit);
        var logRepo = new SqliteFoodLogRepository(personalEngine, personalInit);
        var bodyRepo = new SqliteBodyMeasurementRepository(personalEngine, personalInit);
        var waterRepo = new SqliteWaterLogRepository(personalEngine, personalInit);
        var diary = new DiaryService(logRepo, bodyRepo, profileRepo);

        var slots = await slotRepo.GetAllAsync();
        Assert.Equal(5, slots.Count); // Water + Breakfast, Lunch, Dinner, Snacks
        Assert.True(slots[0].IsWaterTracker);
        var foodSlots = slots.Where(s => !s.IsWaterTracker).ToList();
        Assert.Equal(4, foodSlots.Count);

        var chicken = await foodRepo.UpsertAsync(new FoodItem
        {
            Name = "Chicken Breast",
            CaloriesPer100G = 165,
            ProteinPer100G = 31,
            FatPer100G = 3.6
        });

        var pastDate = new DateOnly(2026, 10, 15);
        await diary.LogFoodItemAsync(pastDate, foodSlots[0].Id, chicken, grams: 200);

        var entries = await logRepo.GetByDateAsync(pastDate);
        Assert.Single(entries);
        Assert.Equal(330, entries[0].CaloriesKcal);
        Assert.Equal(62, entries[0].ProteinG);

        var totals = await logRepo.GetDailyCalorieTotalsAsync(new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31));
        Assert.Equal(330, totals[pastDate]);

        // Edit quantity in place (200g -> 100g) and verify nutrient rescaling
        await diary.UpdateEntryQuantityAsync(entries[0], newGrams: 100, foodSlots[1].Id);
        var updated = await logRepo.GetByDateAsync(pastDate);
        Assert.Equal(165, updated[0].CaloriesKcal);
        Assert.Equal(foodSlots[1].Id, updated[0].MealSlotId);

        // Copy day entries to next day
        var nextDay = pastDate.AddDays(1);
        var copiedCount = await diary.CopyEntriesFromDateAsync(pastDate, nextDay);
        Assert.Equal(1, copiedCount);
        var nextEntries = await logRepo.GetByDateAsync(nextDay);
        Assert.Single(nextEntries);
        Assert.Equal(165, nextEntries[0].CaloriesKcal);

        // Water log persistence
        await waterRepo.SaveAsync(new WaterLog { Date = pastDate, AmountMl = 1750 });
        var loadedWater = await waterRepo.GetByDateAsync(pastDate);
        Assert.Equal(1750, loadedWater.AmountMl);

        // Water slot can be reordered below all food slots, disabled, stay disabled across re-init, and re-enabled
        var waterSlot = slots.First(s => s.IsWaterTracker);
        waterSlot.SortOrder = 99;
        await slotRepo.SaveAsync(waterSlot);
        var reordered = await slotRepo.GetAllAsync();
        Assert.True(reordered[^1].IsWaterTracker);

        await slotRepo.DeleteOrArchiveAsync(MealSlot.WaterSlotId);
        var afterDisable = await slotRepo.GetAllAsync();
        Assert.Equal(4, afterDisable.Count);
        Assert.DoesNotContain(afterDisable, s => s.IsWaterTracker);

        // Re-running schema initialization must keep Water disabled when archived
        personalInit.ResetInitializationState();
        await personalInit.EnsureCreatedAsync();
        var afterReinit = await slotRepo.GetAllAsync();
        Assert.DoesNotContain(afterReinit, s => s.IsWaterTracker);

        // Re-enable Water slot and verify past water logs stay intact
        var archivedWater = (await slotRepo.GetAllAsync(includeArchived: true)).First(s => s.IsWaterTracker);
        archivedWater.IsArchived = false;
        await slotRepo.SaveAsync(archivedWater);
        Assert.Contains(await slotRepo.GetAllAsync(), s => s.IsWaterTracker);
        Assert.Equal(1750, (await waterRepo.GetByDateAsync(pastDate)).AmountMl);

        // Verify strict separation: foods.sqlite has NO personal tables, personal.sqlite has NO FoodItems table
        var foodDbTables = await foodsEngine.QueryAsync("SELECT name FROM sqlite_master WHERE type='table';");
        var foodTableNames = foodDbTables.Select(r => r["name"].GetString()).ToList();
        Assert.Contains("FoodItems", foodTableNames);
        Assert.DoesNotContain("FoodLogEntries", foodTableNames);
        Assert.DoesNotContain("UserProfiles", foodTableNames);
        Assert.DoesNotContain("BodyMeasurements", foodTableNames);

        var personalDbTables = await personalEngine.QueryAsync("SELECT name FROM sqlite_master WHERE type='table';");
        var personalTableNames = personalDbTables.Select(r => r["name"].GetString()).ToList();
        Assert.Contains("FoodLogEntries", personalTableNames);
        Assert.Contains("UserProfiles", personalTableNames);
        Assert.DoesNotContain("FoodItems", personalTableNames);

        // Verify PinCalorieSummary, SummaryStyle (Standard/Compact/Minimal), and ShowFoodsInBottomNav defaults and persistence
        var profile = await profileRepo.GetOrCreateAsync();
        Assert.True(profile.PinCalorieSummary);
        Assert.Equal(CalorieSummaryStyle.Standard, profile.SummaryStyle);
        Assert.True(profile.ShowFoodsInBottomNav);

        profile.PinCalorieSummary = false;
        profile.SummaryStyle = CalorieSummaryStyle.Compact;
        profile.ShowFoodsInBottomNav = false;
        await profileRepo.SaveAsync(profile);

        var reloadedCompact = await profileRepo.GetOrCreateAsync();
        Assert.False(reloadedCompact.PinCalorieSummary);
        Assert.Equal(CalorieSummaryStyle.Compact, reloadedCompact.SummaryStyle);
        Assert.False(reloadedCompact.ShowFoodsInBottomNav);

        profile.SummaryStyle = CalorieSummaryStyle.Minimal;
        await profileRepo.SaveAsync(profile);
        Assert.Equal(CalorieSummaryStyle.Minimal, (await profileRepo.GetOrCreateAsync()).SummaryStyle);
    }

    [Fact]
    public void GoalWeightCalculator_ComputesTdeeRecommendedCaloriesAndProjectedDate()
    {
        var bmr = GoalWeightCalculator.CalculateBmr(weightKg: 85, heightCm: 180, ageYears: 30, BiologicalSex.Male);
        Assert.Equal(1830, bmr);

        var tdee = GoalWeightCalculator.CalculateTdee(85, 180, 30, BiologicalSex.Male, ActivityLevel.Moderate);
        Assert.Equal(2836, tdee);

        var rec = GoalWeightCalculator.CalculateRecommendedDailyCalories(tdee!.Value, weeklyWeightChangeKg: -0.5);
        Assert.Equal(2286, rec);

        // Losing 5 kg at a 550 kcal/day deficit = (5 * 7700) / 550 = 70 days
        var start = new DateOnly(2026, 11, 20);
        var proj = GoalWeightCalculator.ProjectGoalDate(start, currentWeightKg: 85, goalWeightKg: 80, tdee: 2836, dailyCalorieIntake: 2286);
        Assert.True(proj.IsMovingTowardGoal);
        Assert.False(proj.AlreadyReached);
        Assert.Equal(70, proj.DaysToGoal);
        Assert.Equal(start.AddDays(70), proj.EstimatedDate);

        // Eating above TDEE when trying to lose -> not moving toward goal
        var stalled = GoalWeightCalculator.ProjectGoalDate(start, 85, 80, tdee: 2836, dailyCalorieIntake: 3000);
        Assert.False(stalled.IsMovingTowardGoal);
        Assert.Null(stalled.EstimatedDate);
    }

    [Fact]
    public void GoalWeightCalculator_AlignsWeeklyPaceDirectionToGoalWeight()
    {
        // Losing goal flips positive/zero pace to loss, keeps existing loss pace
        Assert.Equal(-0.25, GoalWeightCalculator.AlignWeeklyPaceToGoal(85, 78, 0.25));
        Assert.Equal(-0.5, GoalWeightCalculator.AlignWeeklyPaceToGoal(85, 78, 0.0));
        Assert.Equal(-0.75, GoalWeightCalculator.AlignWeeklyPaceToGoal(85, 78, -0.75));

        // Gaining goal flips negative/zero pace to gain (capped at +0.5), keeps existing gain pace
        Assert.Equal(0.5, GoalWeightCalculator.AlignWeeklyPaceToGoal(70, 78, -1.0));
        Assert.Equal(0.25, GoalWeightCalculator.AlignWeeklyPaceToGoal(70, 78, -0.25));
        Assert.Equal(0.25, GoalWeightCalculator.AlignWeeklyPaceToGoal(70, 78, 0.0));
        Assert.Equal(0.5, GoalWeightCalculator.AlignWeeklyPaceToGoal(70, 78, 0.5));

        // Equal goal resets pace to maintain (0.0)
        Assert.Equal(0.0, GoalWeightCalculator.AlignWeeklyPaceToGoal(80, 80, -0.5));
    }

    [Fact]
    public void UsdaParser_ExtractsNutrientsAndConvertsSodiumToSalt()
    {
        const string json = """
            {
              "foods": [
                {
                  "fdcId": 2021609,
                  "description": "SUGAR",
                  "brandName": "WEIS",
                  "gtinUpc": "041493647402",
                  "servingSize": 4.0,
                  "householdServingFullText": "1 Tbsp",
                  "foodNutrients": [
                    { "nutrientId": 1008, "nutrientNumber": "208", "unitName": "KCAL", "value": 375 },
                    { "nutrientId": 1005, "nutrientNumber": "205", "unitName": "G", "value": 100 },
                    { "nutrientId": 2000, "nutrientNumber": "269", "unitName": "G", "value": 100 },
                    { "nutrientId": 1093, "nutrientNumber": "307", "unitName": "MG", "value": 400 }
                  ]
                }
              ]
            }
            """;
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var items = OpenFoodFactsClient.ParseUsdaResponse(doc.RootElement);

        Assert.Single(items);
        Assert.Equal("Sugar", items[0].Name);
        Assert.Equal("WEIS", items[0].Brand);
        Assert.Equal("041493647402", items[0].Barcode);
        Assert.Equal(375, items[0].CaloriesPer100G);
        Assert.Equal(100, items[0].CarbsPer100G);
        Assert.Equal(100, items[0].SugarsPer100G);
        Assert.Equal(1.0, items[0].SaltPer100G); // 400mg sodium = 0.4g * 2.5 = 1.0g salt
    }

    [Fact]
    public async Task BackupService_ReportsPositiveDatabaseSizesForBothDatabases()
    {
        using var personalEngine = new InMemoryPersonalSqliteEngine();
        using var foodsEngine = new InMemoryFoodsSqliteEngine();
        var personalInit = new PersonalSqliteSchemaInitializer(personalEngine);
        var foodsInit = new FoodsSqliteSchemaInitializer(foodsEngine, personalEngine);
        var backupService = new SqliteBackupService(personalEngine, personalInit, foodsEngine, foodsInit);
        var foodRepo = new SqliteFoodItemRepository(foodsEngine, foodsInit);

        var initialPersonalBytes = await backupService.GetPersonalDatabaseSizeBytesAsync();
        var initialFoodsBytes = await backupService.GetFoodsDatabaseSizeBytesAsync();

        Assert.True(initialPersonalBytes > 0);
        Assert.True(initialFoodsBytes > 0);

        for (var i = 0; i < 40; i++)
        {
            await foodRepo.UpsertAsync(new FoodItem
            {
                Name = $"Sample Food Item {i} with long description text",
                Brand = "Brand Name",
                Barcode = $"0000000000{i:000}",
                Source = FoodSource.Custom,
                CaloriesPer100G = 250 + i
            });
        }

        var expandedFoodsBytes = await backupService.GetFoodsDatabaseSizeBytesAsync();
        Assert.True(expandedFoodsBytes >= initialFoodsBytes);
    }

    [Fact]
    public async Task DuplicateEntry_CreatesIndependentEntryOnSameOrDifferentMealAndDate()
    {
        using var personalEngine = new InMemoryPersonalSqliteEngine();
        using var foodsEngine = new InMemoryFoodsSqliteEngine();
        var personalInit = new PersonalSqliteSchemaInitializer(personalEngine);
        var foodsInit = new FoodsSqliteSchemaInitializer(foodsEngine, personalEngine);

        var profileRepo = new SqliteUserProfileRepository(personalEngine, personalInit);
        var slotRepo = new SqliteMealSlotRepository(personalEngine, personalInit);
        var foodRepo = new SqliteFoodItemRepository(foodsEngine, foodsInit);
        var logRepo = new SqliteFoodLogRepository(personalEngine, personalInit);
        var bodyRepo = new SqliteBodyMeasurementRepository(personalEngine, personalInit);
        var diary = new DiaryService(logRepo, bodyRepo, profileRepo);

        var foodSlots = (await slotRepo.GetAllAsync()).Where(s => !s.IsWaterTracker).ToList();
        var chicken = await foodRepo.UpsertAsync(new FoodItem
        {
            Name = "Chicken Breast",
            CaloriesPer100G = 165,
            ProteinPer100G = 31,
            FatPer100G = 3.6
        });

        var day1 = new DateOnly(2026, 11, 20);
        var day2 = day1.AddDays(1);
        var original = await diary.LogFoodItemAsync(day1, foodSlots[0].Id, chicken, grams: 200, servingLabel: "1 large fillet");

        // Duplicate to same day & same slot with unchanged quantity (preserves label, creates distinct Id)
        var sameSlotDup = await diary.DuplicateEntryAsync(original, day1, foodSlots[0].Id, 200);
        Assert.NotEqual(original.Id, sameSlotDup.Id);
        Assert.Equal("1 large fillet", sameSlotDup.ServingLabel);
        Assert.Equal(330, sameSlotDup.CaloriesKcal);

        var day1Entries = await logRepo.GetByDateAsync(day1);
        Assert.Equal(2, day1Entries.Count);

        // Duplicate to a different date, meal slot, and adjusted quantity (200g -> 150g)
        var otherDayDup = await diary.DuplicateEntryAsync(original, day2, foodSlots[2].Id, 150);
        Assert.NotEqual(original.Id, otherDayDup.Id);
        Assert.Equal(day2, otherDayDup.Date);
        Assert.Equal(foodSlots[2].Id, otherDayDup.MealSlotId);
        Assert.Equal(150, otherDayDup.QuantityGrams);
        Assert.Equal("150g", otherDayDup.ServingLabel);
        Assert.Equal(247.5, otherDayDup.CaloriesKcal);
        Assert.Equal(46.5, otherDayDup.ProteinG);

        // Original remains untouched
        var reloadedOriginal = (await logRepo.GetByDateAsync(day1)).Single(e => e.Id == original.Id);
        Assert.Equal(200, reloadedOriginal.QuantityGrams);
        Assert.Equal("1 large fillet", reloadedOriginal.ServingLabel);

        // Edit in place can move an entry to another day while preserving its ServingLabel when grams unchanged
        await diary.UpdateEntryQuantityAsync(sameSlotDup, newGrams: 200, foodSlots[1].Id, newDate: day2);
        Assert.Single(await logRepo.GetByDateAsync(day1));
        var day2Entries = await logRepo.GetByDateAsync(day2);
        Assert.Equal(2, day2Entries.Count);
        var moved = day2Entries.Single(e => e.Id == sameSlotDup.Id);
        Assert.Equal(foodSlots[1].Id, moved.MealSlotId);
        Assert.Equal("1 large fillet", moved.ServingLabel);
    }

    [Fact]
    public async Task FoodLogging_RemembersCustomPortionsAndSupportsGramsAndMlUnits()
    {
        using var personalEngine = new InMemoryPersonalSqliteEngine();
        using var foodsEngine = new InMemoryFoodsSqliteEngine();
        var personalInit = new PersonalSqliteSchemaInitializer(personalEngine);
        var foodsInit = new FoodsSqliteSchemaInitializer(foodsEngine, personalEngine);

        var profileRepo = new SqliteUserProfileRepository(personalEngine, personalInit);
        var slotRepo = new SqliteMealSlotRepository(personalEngine, personalInit);
        var foodRepo = new SqliteFoodItemRepository(foodsEngine, foodsInit);
        var logRepo = new SqliteFoodLogRepository(personalEngine, personalInit);
        var bodyRepo = new SqliteBodyMeasurementRepository(personalEngine, personalInit);
        var diary = new DiaryService(logRepo, bodyRepo, profileRepo);

        var foodSlots = (await slotRepo.GetAllAsync()).Where(s => !s.IsWaterTracker).ToList();
        var coffee = await foodRepo.UpsertAsync(new FoodItem
        {
            Name = "Black Coffee",
            MeasurementUnit = "ml",
            ServingSizeG = 237,
            ServingDescription = "1 cup (237ml)",
            CaloriesPer100G = 2
        });

        var loadedCoffee = await foodRepo.GetByIdAsync(coffee.Id);
        Assert.NotNull(loadedCoffee);
        Assert.Equal("ml", loadedCoffee!.UnitLabel);

        var day = new DateOnly(2026, 11, 21);

        // Log custom 237ml serving
        var first = await diary.LogFoodItemAsync(day, foodSlots[0].Id, coffee, grams: 237, unit: "ml");
        Assert.Equal("ml", first.MeasurementUnit);
        Assert.Equal("237ml", first.ServingLabel);

        var portions1 = await logRepo.GetRecentPortionsForFoodAsync(coffee.Id);
        Assert.Single(portions1);
        Assert.Equal(new SavedFoodPortion(237, "ml"), portions1[0]);

        // Log 350ml, then 237ml again -> deduplicated, most recently used first
        await Task.Delay(5);
        await diary.LogFoodItemAsync(day, foodSlots[0].Id, coffee, grams: 350, unit: "ml");
        await Task.Delay(5);
        await diary.LogFoodItemAsync(day, foodSlots[0].Id, coffee, grams: 237, unit: "ml");

        var portions2 = await logRepo.GetRecentPortionsForFoodAsync(coffee.Id);
        Assert.Equal(2, portions2.Count);
        Assert.Equal(new SavedFoodPortion(237, "ml"), portions2[0]);
        Assert.Equal(new SavedFoodPortion(350, "ml"), portions2[1]);

        // Editing unit from ml -> g updates ServingLabel and MeasurementUnit
        await diary.UpdateEntryQuantityAsync(first, newGrams: 250, foodSlots[0].Id, newUnit: "g");
        var updatedFirst = (await logRepo.GetByDateAsync(day)).Single(e => e.Id == first.Id);
        Assert.Equal("g", updatedFirst.MeasurementUnit);
        Assert.Equal("250g", updatedFirst.ServingLabel);

        // Duplicating with custom unit preserves target unit
        var duplicatedMl = await diary.DuplicateEntryAsync(updatedFirst, day, foodSlots[1].Id, targetGrams: 200, targetUnit: "ml");
        Assert.Equal("ml", duplicatedMl.MeasurementUnit);
        Assert.Equal("200ml", duplicatedMl.ServingLabel);

        // Logging multiple servings (e.g. 5 × 48g bar) stores explicit servings, total grams, descriptive label, and 5x nutrients
        var bar = await foodRepo.UpsertAsync(new FoodItem
        {
            Name = "Oat Bar",
            ServingSizeG = 48,
            CaloriesPer100G = 400,
            ProteinPer100G = 10
        });
        var fiveBars = await diary.LogFoodItemAsync(
            day,
            foodSlots[2].Id,
            bar,
            grams: 240,
            servingLabel: "5 × 48g (240g)",
            unit: "g",
            servings: 5);
        Assert.Equal(240, fiveBars.QuantityGrams);
        Assert.Equal(5, fiveBars.Servings);
        Assert.Equal("5 × 48g (240g)", fiveBars.ServingLabel);
        Assert.Equal(960, fiveBars.CaloriesKcal);
        Assert.Equal(24, fiveBars.ProteinG);

        // USDA parser detects ml vs g from servingSizeUnit
        const string usdaJson = """
            {
              "foods": [
                {
                  "fdcId": 1001,
                  "description": "Brewed Coffee",
                  "servingSize": 237.0,
                  "servingSizeUnit": "ml",
                  "foodNutrients": [
                    { "nutrientId": 1008, "nutrientNumber": "208", "unitName": "KCAL", "value": 1 }
                  ]
                },
                {
                  "fdcId": 1002,
                  "description": "Apple",
                  "servingSize": 182.0,
                  "servingSizeUnit": "g",
                  "foodNutrients": [
                    { "nutrientId": 1008, "nutrientNumber": "208", "unitName": "KCAL", "value": 52 }
                  ]
                }
              ]
            }
            """;
        using var doc = System.Text.Json.JsonDocument.Parse(usdaJson);
        var parsed = OpenFoodFactsClient.ParseUsdaResponse(doc.RootElement);
        Assert.Equal(2, parsed.Count);
        Assert.Equal("ml", parsed[0].MeasurementUnit);
        Assert.Equal("g", parsed[1].MeasurementUnit);
    }

    [Fact]
    public async Task SchemaInitializers_HandleConcurrentUpgradeMigrationsWithoutDuplicateColumnErrors()
    {
        using var personalEngine = new InMemoryPersonalSqliteEngine();
        using var foodsEngine = new InMemoryFoodsSqliteEngine();

        // Simulate legacy schemas before PinCalorieSummary, ColorScheme, MeasurementUnit columns existed
        await personalEngine.ExecuteAsync("""
            CREATE TABLE UserProfiles (
                Id TEXT PRIMARY KEY,
                DailyCalorieGoal REAL NOT NULL DEFAULT 2000,
                ProteinGoalG REAL NOT NULL DEFAULT 120,
                CarbsGoalG REAL NOT NULL DEFAULT 225,
                FatGoalG REAL NOT NULL DEFAULT 65,
                SaturatedFatGoalG REAL NOT NULL DEFAULT 20,
                SugarGoalG REAL NOT NULL DEFAULT 45,
                SaltGoalG REAL NOT NULL DEFAULT 6,
                FibreGoalG REAL NOT NULL DEFAULT 30,
                HeightCm REAL NULL,
                BiologicalSex INTEGER NOT NULL DEFAULT 0,
                UnitSystem INTEGER NOT NULL DEFAULT 0,
                UpdatedAtUtc TEXT NOT NULL
            );
            """);

        await personalEngine.ExecuteAsync("""
            CREATE TABLE FoodLogEntries (
                Id TEXT PRIMARY KEY,
                Date TEXT NOT NULL,
                MealSlotId TEXT NOT NULL,
                FoodItemId TEXT NULL,
                MealId TEXT NULL,
                NameSnapshot TEXT NOT NULL,
                BrandSnapshot TEXT NULL,
                QuantityGrams REAL NOT NULL,
                Servings REAL NOT NULL DEFAULT 1,
                ServingLabel TEXT NOT NULL DEFAULT '100g',
                CaloriesKcal REAL NOT NULL,
                FatG REAL NOT NULL,
                SaturatedFatG REAL NOT NULL,
                CarbsG REAL NOT NULL,
                SugarsG REAL NOT NULL,
                FibreG REAL NOT NULL,
                ProteinG REAL NOT NULL,
                SaltG REAL NOT NULL,
                IsDeleted INTEGER NOT NULL DEFAULT 0,
                LoggedAtUtc TEXT NOT NULL,
                UpdatedAtUtc TEXT NOT NULL
            );
            """);

        await foodsEngine.ExecuteAsync("""
            CREATE TABLE FoodItems (
                Id TEXT PRIMARY KEY,
                Name TEXT NOT NULL,
                Brand TEXT NULL,
                Barcode TEXT NULL,
                ExternalId TEXT NULL,
                Source INTEGER NOT NULL DEFAULT 0,
                ServingSizeG REAL NOT NULL DEFAULT 100,
                ServingDescription TEXT NOT NULL DEFAULT '100g',
                CaloriesPer100G REAL NOT NULL DEFAULT 0,
                FatPer100G REAL NOT NULL DEFAULT 0,
                SaturatedFatPer100G REAL NOT NULL DEFAULT 0,
                CarbsPer100G REAL NOT NULL DEFAULT 0,
                SugarsPer100G REAL NOT NULL DEFAULT 0,
                FibrePer100G REAL NOT NULL DEFAULT 0,
                ProteinPer100G REAL NOT NULL DEFAULT 0,
                SaltPer100G REAL NOT NULL DEFAULT 0,
                IsDeleted INTEGER NOT NULL DEFAULT 0,
                UpdatedAtUtc TEXT NOT NULL
            );
            """);

        var personalInit = new PersonalSqliteSchemaInitializer(personalEngine);
        var foodsInit = new FoodsSqliteSchemaInitializer(foodsEngine, personalEngine);

        // Concurrent EnsureCreatedAsync calls (as occurs between AppLayout & DiaryPage after an app update)
        var tasks = new List<Task>();
        for (var i = 0; i < 6; i++)
        {
            tasks.Add(personalInit.EnsureCreatedAsync());
            tasks.Add(foodsInit.EnsureCreatedAsync());
        }
        await Task.WhenAll(tasks);

        var profileRepo = new SqliteUserProfileRepository(personalEngine, personalInit);
        var profile = await profileRepo.GetOrCreateAsync();
        Assert.True(profile.PinCalorieSummary);
        Assert.Equal(CalorieSummaryStyle.Standard, profile.SummaryStyle);
        Assert.True(profile.ShowFoodsInBottomNav);

        // Also verify upgrading an existing DB that had CompactCalorieSummary = 1 migrates cleanly to Minimal
        using var upgradePersonalEngine = new InMemoryPersonalSqliteEngine();
        using var upgradeFoodsEngine = new InMemoryFoodsSqliteEngine();
        await upgradePersonalEngine.ExecuteAsync("""
            CREATE TABLE UserProfiles (
                Id TEXT PRIMARY KEY,
                DailyCalorieGoal REAL NOT NULL DEFAULT 2000,
                ProteinGoalG REAL NOT NULL DEFAULT 120,
                CarbsGoalG REAL NOT NULL DEFAULT 225,
                FatGoalG REAL NOT NULL DEFAULT 65,
                SaturatedFatGoalG REAL NOT NULL DEFAULT 20,
                SugarGoalG REAL NOT NULL DEFAULT 45,
                SaltGoalG REAL NOT NULL DEFAULT 6,
                FibreGoalG REAL NOT NULL DEFAULT 30,
                CompactCalorieSummary INTEGER NOT NULL DEFAULT 0,
                UpdatedAtUtc TEXT NOT NULL
            );
            INSERT INTO UserProfiles (Id, CompactCalorieSummary, UpdatedAtUtc) VALUES ('11111111-1111-1111-1111-111111111199', 1, '2026-11-21T07:00:00Z');
            """);
        var upgradedInit = new PersonalSqliteSchemaInitializer(upgradePersonalEngine);
        var upgradedProfile = await new SqliteUserProfileRepository(upgradePersonalEngine, upgradedInit).GetOrCreateAsync();
        Assert.Equal(CalorieSummaryStyle.Minimal, upgradedProfile.SummaryStyle);

        var foodRepo = new SqliteFoodItemRepository(foodsEngine, foodsInit);
        var item = await foodRepo.UpsertAsync(new FoodItem { Name = "Milk", MeasurementUnit = "ml" });
        Assert.Equal("ml", (await foodRepo.GetByIdAsync(item.Id))!.MeasurementUnit);
    }

    [Fact]
    public async Task CustomFood_CanBeCreatedPartiallyAndEditedLaterWithoutDuplication()
    {
        using var personalEngine = new InMemoryPersonalSqliteEngine();
        using var foodsEngine = new InMemoryFoodsSqliteEngine();
        var foodsInit = new FoodsSqliteSchemaInitializer(foodsEngine, personalEngine);
        var foodRepo = new SqliteFoodItemRepository(foodsEngine, foodsInit);

        // Create a minimal partial custom food
        var partial = await foodRepo.UpsertAsync(new FoodItem
        {
            Name = "Homemade Protein Shake",
            Source = FoodSource.Custom,
            CaloriesPer100G = 95
        });

        // Later edit that same custom food to fill out all remaining details
        var edited = new FoodItem
        {
            Id = partial.Id,
            Name = "Homemade Protein Shake (Updated)",
            Brand = "Kitchen",
            Barcode = "5099999000111",
            Source = FoodSource.Custom,
            MeasurementUnit = "ml",
            ServingSizeG = 250,
            ServingDescription = "1 bottle (250ml)",
            CaloriesPer100G = 102,
            ProteinPer100G = 18.5,
            CarbsPer100G = 4.2,
            SugarsPer100G = 2.1,
            FatPer100G = 1.8,
            SaturatedFatPer100G = 0.7,
            FibrePer100G = 0.9,
            SaltPer100G = 0.25
        };
        await foodRepo.UpsertAsync(edited);

        var all = await foodRepo.GetAllAsync();
        Assert.Single(all);
        var saved = all[0];
        Assert.Equal(partial.Id, saved.Id);
        Assert.Equal("Homemade Protein Shake (Updated)", saved.Name);
        Assert.Equal("Kitchen", saved.Brand);
        Assert.Equal("5099999000111", saved.Barcode);
        Assert.Equal("ml", saved.MeasurementUnit);
        Assert.Equal(250, saved.ServingSizeG);
        Assert.Equal("1 bottle (250ml)", saved.ServingDescription);
        Assert.Equal(102, saved.CaloriesPer100G);
        Assert.Equal(18.5, saved.ProteinPer100G);
        Assert.Equal(4.2, saved.CarbsPer100G);
        Assert.Equal(2.1, saved.SugarsPer100G);
        Assert.Equal(1.8, saved.FatPer100G);
        Assert.Equal(0.7, saved.SaturatedFatPer100G);
        Assert.Equal(0.9, saved.FibrePer100G);
        Assert.Equal(0.25, saved.SaltPer100G);
    }

    [Fact]
    public async Task FoodRepository_GetBySourceAsync_ReturnsOnlyMatchingSourceAndFiltersLocally()
    {
        using var personalEngine = new InMemoryPersonalSqliteEngine();
        using var foodsEngine = new InMemoryFoodsSqliteEngine();
        var foodsInit = new FoodsSqliteSchemaInitializer(foodsEngine, personalEngine);
        var foodRepo = new SqliteFoodItemRepository(foodsEngine, foodsInit);

        var customOats = await foodRepo.UpsertAsync(new FoodItem
        {
            Name = "Overnight Oats",
            Brand = "Homemade Kitchen",
            Barcode = "5099900012345",
            Source = FoodSource.Custom,
            CaloriesPer100G = 320
        });
        await Task.Delay(5);
        var customShake = await foodRepo.UpsertAsync(new FoodItem
        {
            Name = "Berry Smoothie",
            Brand = "BlendCo",
            Source = FoodSource.Custom,
            MeasurementUnit = "ml",
            CaloriesPer100G = 85
        });
        var offOats = await foodRepo.UpsertAsync(new FoodItem
        {
            Name = "Rolled Oats",
            Brand = "Quaker",
            Barcode = "5000108001234",
            ExternalId = "off:5000108001234",
            Source = FoodSource.OpenFoodFacts,
            CaloriesPer100G = 374
        });

        // Returns only FoodSource.Custom items when query is null/blank
        var allCustom = await foodRepo.GetBySourceAsync(FoodSource.Custom);
        Assert.Equal(2, allCustom.Count);
        Assert.DoesNotContain(allCustom, f => f.Id == offOats.Id);

        // Filters custom items case-insensitively by Name, Brand, and partial Barcode, excluding OpenFoodFacts items even when Name matches
        var byName = await foodRepo.GetBySourceAsync(FoodSource.Custom, "oats");
        Assert.Single(byName);
        Assert.Equal(customOats.Id, byName[0].Id);

        var byBrand = await foodRepo.GetBySourceAsync(FoodSource.Custom, "blendco");
        Assert.Single(byBrand);
        Assert.Equal(customShake.Id, byBrand[0].Id);

        var byBarcode = await foodRepo.GetBySourceAsync(FoodSource.Custom, "99000123");
        Assert.Single(byBarcode);
        Assert.Equal(customOats.Id, byBarcode[0].Id);

        // Soft-deleted custom items are excluded
        await foodRepo.SoftDeleteAsync(customShake.Id);
        var remainingCustom = await foodRepo.GetBySourceAsync(FoodSource.Custom);
        Assert.Single(remainingCustom);
        Assert.Equal(customOats.Id, remainingCustom[0].Id);
    }

    [Fact]
    public async Task EditAndDuplicateEntry_SupportsServingsMultiplierAndFormatsDisplay()
    {
        using var personalEngine = new InMemoryPersonalSqliteEngine();
        using var foodsEngine = new InMemoryFoodsSqliteEngine();
        var personalInit = new PersonalSqliteSchemaInitializer(personalEngine);
        var foodsInit = new FoodsSqliteSchemaInitializer(foodsEngine, personalEngine);

        var profileRepo = new SqliteUserProfileRepository(personalEngine, personalInit);
        var slotRepo = new SqliteMealSlotRepository(personalEngine, personalInit);
        var foodRepo = new SqliteFoodItemRepository(foodsEngine, foodsInit);
        var logRepo = new SqliteFoodLogRepository(personalEngine, personalInit);
        var bodyRepo = new SqliteBodyMeasurementRepository(personalEngine, personalInit);
        var diary = new DiaryService(logRepo, bodyRepo, profileRepo);

        var foodSlots = (await slotRepo.GetAllAsync()).Where(s => !s.IsWaterTracker).ToList();
        var bar = await foodRepo.UpsertAsync(new FoodItem
        {
            Name = "Protein Flapjack",
            ServingSizeG = 48,
            CaloriesPer100G = 500,
            ProteinPer100G = 10
        });

        var day = new DateOnly(2026, 11, 21);
        var entry = await diary.LogFoodItemAsync(day, foodSlots[0].Id, bar, grams: 48, servings: 1);
        Assert.Equal("1 serving (48g)", DiaryService.FormatEntryServing(entry));

        // Edit entry to 3 servings (3 x 48g = 144g)
        await diary.UpdateEntryQuantityAsync(
            entry,
            newGrams: 144,
            newMealSlotId: foodSlots[0].Id,
            newUnit: "g",
            newServings: 3,
            newServingLabel: "3 × 48g (144g)");

        var edited = (await logRepo.GetByDateAsync(day)).Single(e => e.Id == entry.Id);
        Assert.Equal(144, edited.QuantityGrams);
        Assert.Equal(3, edited.Servings);
        Assert.Equal("3 × 48g (144g)", edited.ServingLabel);
        Assert.Equal(720, edited.CaloriesKcal);
        Assert.Equal(14.4, edited.ProteinG);
        Assert.Equal("3 servings (144g)", DiaryService.FormatEntryServing(edited));

        // Edit entry keeping total 144g while changing serving count to 2 x 72g
        await diary.UpdateEntryQuantityAsync(
            edited,
            newGrams: 144,
            newMealSlotId: foodSlots[0].Id,
            newUnit: "g",
            newServings: 2,
            newServingLabel: "2 × 72g (144g)");

        var rebucketed = (await logRepo.GetByDateAsync(day)).Single(e => e.Id == entry.Id);
        Assert.Equal(2, rebucketed.Servings);
        Assert.Equal("2 × 72g (144g)", rebucketed.ServingLabel);
        Assert.Equal(720, rebucketed.CaloriesKcal);
        Assert.Equal("2 servings (144g)", DiaryService.FormatEntryServing(rebucketed));

        // Duplicate entry with 5 servings (5 x 48g = 240g)
        var duplicated = await diary.DuplicateEntryAsync(
            rebucketed,
            targetDate: day,
            targetMealSlotId: foodSlots[1].Id,
            targetGrams: 240,
            targetUnit: "g",
            targetServings: 5,
            targetServingLabel: "5 × 48g (240g)");

        Assert.Equal(5, duplicated.Servings);
        Assert.Equal(240, duplicated.QuantityGrams);
        Assert.Equal(1200, duplicated.CaloriesKcal);
        Assert.Equal("5 × 48g (240g)", duplicated.ServingLabel);
        Assert.Equal("5 servings (240g)", DiaryService.FormatEntryServing(duplicated));
    }

    [Fact]
    public async Task QuickCalories_CanBeLoggedEditedDuplicatedAndIncludedInDailyTotals()
    {
        using var personalEngine = new InMemoryPersonalSqliteEngine();
        var personalInit = new PersonalSqliteSchemaInitializer(personalEngine);
        var profileRepo = new SqliteUserProfileRepository(personalEngine, personalInit);
        var slotRepo = new SqliteMealSlotRepository(personalEngine, personalInit);
        var logRepo = new SqliteFoodLogRepository(personalEngine, personalInit);
        var bodyRepo = new SqliteBodyMeasurementRepository(personalEngine, personalInit);
        var diary = new DiaryService(logRepo, bodyRepo, profileRepo);

        var foodSlots = (await slotRepo.GetAllAsync()).Where(s => !s.IsWaterTracker).ToList();
        var day = new DateOnly(2026, 11, 21);

        // Log 300 quick calories without a custom label -> defaults to "Quick Calories"
        var logged = await diary.LogQuickCaloriesAsync(day, foodSlots[0].Id, 300, label: null);
        Assert.True(logged.IsQuickCalorieEntry);
        Assert.Equal("Quick Calories", logged.NameSnapshot);
        Assert.Equal(300, logged.CaloriesKcal);
        Assert.Equal(0, logged.QuantityGrams);
        Assert.Equal(0, logged.ProteinG);
        Assert.Equal("Quick calories", DiaryService.FormatEntryServing(logged));

        var dayTotals = await logRepo.GetDailyCalorieTotalsAsync(day, day);
        Assert.Equal(300, dayTotals[day]);

        // Edit quick calories to 450 kcal with a custom label in another meal slot
        await diary.UpdateQuickCaloriesAsync(logged, 450, "Office cake", foodSlots[1].Id, day);
        var edited = (await logRepo.GetByDateAsync(day)).Single(e => e.Id == logged.Id);
        Assert.True(edited.IsQuickCalorieEntry);
        Assert.Equal("Office cake", edited.NameSnapshot);
        Assert.Equal(450, edited.CaloriesKcal);
        Assert.Equal(foodSlots[1].Id, edited.MealSlotId);

        // Duplicate quick calories to next day with updated amount and label
        var nextDay = day.AddDays(1);
        var duplicated = await diary.DuplicateQuickCaloriesAsync(edited, nextDay, foodSlots[2].Id, 200, "Snack");
        Assert.NotEqual(edited.Id, duplicated.Id);
        Assert.True(duplicated.IsQuickCalorieEntry);
        Assert.Equal(nextDay, duplicated.Date);
        Assert.Equal(foodSlots[2].Id, duplicated.MealSlotId);
        Assert.Equal("Snack", duplicated.NameSnapshot);
        Assert.Equal(200, duplicated.CaloriesKcal);

        // Original remains unchanged at 450 kcal
        var reloadedOriginal = (await logRepo.GetByDateAsync(day)).Single(e => e.Id == logged.Id);
        Assert.Equal(450, reloadedOriginal.CaloriesKcal);
        Assert.Equal("Office cake", reloadedOriginal.NameSnapshot);
    }

    private sealed class InMemoryKeyValueStorage : IKeyValueStorage
    {
        private readonly Dictionary<string, string> _data = new();
        public Task<string?> GetAsync(string key, CancellationToken ct = default) =>
            Task.FromResult(_data.TryGetValue(key, out var v) ? v : null);
        public Task SetAsync(string key, string value, CancellationToken ct = default)
        {
            _data[key] = value;
            return Task.CompletedTask;
        }
        public Task RemoveAsync(string key, CancellationToken ct = default)
        {
            _data.Remove(key);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;
        public List<HttpRequestMessage> Requests { get; } = new();

        public FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) => _handler = handler;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(_handler(request));
        }
    }

    [Fact]
    public async Task SupabaseAuthService_SignInRestoreRefreshAndSignOut_WorksWithPublishableKey()
    {
        var userId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var tierToReturn = "free";
        var handler = new FakeHttpHandler(req =>
        {
            Assert.True(req.Headers.TryGetValues("apikey", out var apiKeys));
            Assert.Equal("sb_publishable_test_key", apiKeys.Single());

            var path = req.RequestUri!.PathAndQuery;
            if (path.StartsWith("/auth/v1/token?grant_type=password", StringComparison.Ordinal))
            {
                // Publishable keys are not JWTs and must never be sent as Authorization: Bearer
                Assert.Null(req.Headers.Authorization);
                var json = $$"""
                    {
                      "access_token": "jwt-access-1",
                      "refresh_token": "refresh-1",
                      "expires_in": 3600,
                      "user": { "id": "{{userId}}", "email": "user@example.com" }
                    }
                    """;
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                };
            }

            if (path.StartsWith("/rest/v1/user_entitlements", StringComparison.Ordinal))
            {
                Assert.Equal("Bearer", req.Headers.Authorization?.Scheme);
                Assert.Equal("jwt-access-1", req.Headers.Authorization?.Parameter);
                var json = $$"""[{ "tier": "{{tierToReturn}}", "valid_until": null }]""";
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                };
            }

            if (path.StartsWith("/auth/v1/logout", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.NoContent);
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        });

        var options = new SupabaseOptions
        {
            Url = "https://example.supabase.co",
            PublishableKey = "sb_publishable_test_key"
        };
        var storage = new InMemoryKeyValueStorage();
        using var http = new HttpClient(handler);
        var auth = new SupabaseAuthService(http, options, storage);

        Assert.False(auth.IsAuthenticated);
        Assert.Equal(AccountTier.Guest, auth.CurrentTier);

        var signIn = await auth.SignInAsync("user@example.com", "secret123");
        Assert.True(signIn.Succeeded);
        Assert.True(auth.IsAuthenticated);
        Assert.Equal(userId, auth.CurrentSession!.UserId);
        Assert.Equal("user@example.com", auth.CurrentSession.Email);
        Assert.Equal(AccountTier.Free, auth.CurrentTier);

        // Fresh service instance restores session from storage and picks up upgraded Pro entitlement
        tierToReturn = "pro";
        var restoredAuth = new SupabaseAuthService(http, options, storage);
        await restoredAuth.InitializeAsync();
        Assert.True(restoredAuth.IsAuthenticated);
        Assert.Equal(AccountTier.Pro, restoredAuth.CurrentTier);

        // Sign out clears memory and persisted storage
        await restoredAuth.SignOutAsync();
        Assert.False(restoredAuth.IsAuthenticated);
        Assert.Equal(AccountTier.Guest, restoredAuth.CurrentTier);
        Assert.Null(await storage.GetAsync("ct.supabase.session.v1"));
    }

    [Fact]
    public async Task MealSlots_SeededWithDeterministicIds()
    {
        using var personalEngine = new InMemoryPersonalSqliteEngine();
        var personalInit = new PersonalSqliteSchemaInitializer(personalEngine);
        var slotRepo = new SqliteMealSlotRepository(personalEngine, personalInit);

        var slots = await slotRepo.GetAllAsync();
        Assert.Contains(slots, s => s.Id == MealSlot.BreakfastSlotId && s.Name == "Breakfast");
        Assert.Contains(slots, s => s.Id == MealSlot.LunchSlotId && s.Name == "Lunch");
        Assert.Contains(slots, s => s.Id == MealSlot.DinnerSlotId && s.Name == "Dinner");
        Assert.Contains(slots, s => s.Id == MealSlot.SnacksSlotId && s.Name == "Snacks");
        Assert.Contains(slots, s => s.Id == MealSlot.WaterSlotId && s.IsWaterTracker);
    }

    [Fact]
    public async Task HybridFoodCatalog_BarcodeLookupAndCustomFoodSync_WorkEndToEnd()
    {
        using var personalEngine = new InMemoryPersonalSqliteEngine();
        using var foodsEngine = new InMemoryFoodsSqliteEngine();
        var foodsInit = new FoodsSqliteSchemaInitializer(foodsEngine, personalEngine);
        var foodRepo = new SqliteFoodItemRepository(foodsEngine, foodsInit);

        var userId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var remoteCloudId = Guid.Parse("22222222-2222-2222-2222-222222222201");
        var remoteCustomId = Guid.Parse("22222222-2222-2222-2222-222222222202");
        var sharedCachePosts = 0;
        var customPushPosts = 0;

        var handler = new FakeHttpHandler(req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (req.Method == HttpMethod.Post && path.StartsWith("/auth/v1/token?grant_type=password", StringComparison.Ordinal))
            {
                var json = $$"""
                    {
                      "access_token": "jwt-catalog-1",
                      "refresh_token": "ref-1",
                      "expires_in": 3600,
                      "user": { "id": "{{userId}}", "email": "user@example.com" }
                    }
                    """;
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Get && path.StartsWith("/rest/v1/user_entitlements", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("""[{ "tier": "free", "valid_until": null }]""", System.Text.Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Get && path.Contains("barcode=eq.7777777777777", StringComparison.Ordinal))
            {
                var json = $$"""
                    [{
                      "id": "{{remoteCloudId}}",
                      "owner_user_id": null,
                      "name": "Cloud Almond Milk",
                      "brand": "Alpro",
                      "barcode": "7777777777777",
                      "source": 1,
                      "serving_size_g": 200,
                      "serving_description": "1 glass (200ml)",
                      "measurement_unit": "ml",
                      "calories_per_100g": 24,
                      "protein_per_100g": 0.5,
                      "carbs_per_100g": 3.0,
                      "fat_per_100g": 1.1,
                      "is_deleted": false,
                      "updated_at_utc": "2026-12-04T20:00:00Z"
                    }]
                    """;
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Get && path.Contains("barcode=eq.5000159461122", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("[]", System.Text.Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Get && path.Contains($"owner_user_id=eq.{userId}", StringComparison.Ordinal))
            {
                var json = $$"""
                    [{
                      "id": "{{remoteCustomId}}",
                      "owner_user_id": "{{userId}}",
                      "name": "Cloud Overnight Oats",
                      "brand": "Home",
                      "source": 0,
                      "serving_size_g": 100,
                      "serving_description": "100g",
                      "measurement_unit": "g",
                      "calories_per_100g": 340,
                      "is_deleted": false,
                      "updated_at_utc": "2026-12-04T20:00:00Z"
                    }]
                    """;
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Post && path.StartsWith("/rest/v1/food_items", StringComparison.Ordinal))
            {
                if (path.Contains("on_conflict=id", StringComparison.Ordinal))
                    customPushPosts++;
                else
                    sharedCachePosts++;

                return new HttpResponseMessage(System.Net.HttpStatusCode.Created);
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        });

        var options = new SupabaseOptions { Url = "https://example.supabase.co", PublishableKey = "sb_publishable_test_key" };
        using var http = new HttpClient(handler);
        var auth = new SupabaseAuthService(http, options, new InMemoryKeyValueStorage());
        var catalog = new SupabaseFoodCatalogService(http, options, auth);
        var fakeOff = new FakeOpenFoodFactsClient();
        var lookup = new FoodLookupService(foodRepo, fakeOff, catalog);

        // 1. Guest barcode hit in Supabase shared catalog -> skips Open Food Facts completely & caches locally!
        var cloudHit = await lookup.LookupByBarcodeAsync("7777777777777");
        Assert.NotNull(cloudHit.Item);
        Assert.Equal("Cloud Almond Milk", cloudHit.Item!.Name);
        Assert.Equal("ml", cloudHit.Item.MeasurementUnit);
        Assert.Equal(0, fakeOff.BarcodeCalls);
        Assert.NotNull(await foodRepo.GetByBarcodeAsync("7777777777777"));

        // 2. Sign in -> barcode miss in Supabase falls back to OFF, saves locally, and caches to Supabase shared catalog!
        var signIn = await auth.SignInAsync("user@example.com", "secret123");
        Assert.True(signIn.Succeeded);

        var offHit = await lookup.LookupByBarcodeAsync("5000159461122");
        Assert.NotNull(offHit.Item);
        Assert.Equal("Snickers Bar", offHit.Item!.Name);
        Assert.Equal(1, fakeOff.BarcodeCalls);
        Assert.Equal(1, sharedCachePosts);

        // 3. SyncCustomFoodsAsync pulls remote private custom food & pushes local custom food
        await foodRepo.UpsertAsync(new FoodItem
        {
            Name = "Local Protein Pancakes",
            Source = FoodSource.Custom,
            CaloriesPer100G = 210
        });
        var synced = await catalog.SyncCustomFoodsAsync(foodRepo);
        Assert.Equal(2, synced);
        Assert.Equal(1, customPushPosts);
        var customFoods = await foodRepo.GetBySourceAsync(FoodSource.Custom);
        Assert.Contains(customFoods, f => f.Id == remoteCustomId && f.Name == "Cloud Overnight Oats");
        Assert.Contains(customFoods, f => f.Name == "Local Protein Pancakes");
    }

    [Fact]
    public async Task SupabasePersonalSync_RespectsFree14DayWindow_PreservesOlderLocalHistory_AndBackfillsOnPro()
    {
        using var personalEngine = new InMemoryPersonalSqliteEngine();
        using var foodsEngine = new InMemoryFoodsSqliteEngine();
        var personalInit = new PersonalSqliteSchemaInitializer(personalEngine);
        var foodsInit = new FoodsSqliteSchemaInitializer(foodsEngine, personalEngine);

        var profileRepo = new SqliteUserProfileRepository(personalEngine, personalInit);
        var slotRepo = new SqliteMealSlotRepository(personalEngine, personalInit);
        var mealRepo = new SqliteMealRepository(personalEngine, personalInit);
        var logRepo = new SqliteFoodLogRepository(personalEngine, personalInit);
        var bodyRepo = new SqliteBodyMeasurementRepository(personalEngine, personalInit);
        var waterRepo = new SqliteWaterLogRepository(personalEngine, personalInit);
        var foodRepo = new SqliteFoodItemRepository(foodsEngine, foodsInit);
        var diary = new DiaryService(logRepo, bodyRepo, profileRepo);

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var oldDate = today.AddDays(-30);
        var userId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var remoteEntryId = Guid.Parse("33333333-3333-3333-3333-333333333301");
        var currentTier = "free";
        var pushedFoodLogBodies = new List<string>();

        await diary.LogQuickCaloriesAsync(today, MealSlot.BreakfastSlotId, 350, "Recent Breakfast");
        await diary.LogQuickCaloriesAsync(oldDate, MealSlot.LunchSlotId, 600, "Old Historical Lunch");
        await waterRepo.SaveAsync(new WaterLog { Date = today, AmountMl = 1500 });

        var futureIso = DateTime.UtcNow.AddMinutes(5).ToString("O");
        var handler = new FakeHttpHandler(req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (req.Method == HttpMethod.Post && path.StartsWith("/auth/v1/token?grant_type=password", StringComparison.Ordinal))
            {
                var json = $$"""
                    {
                      "access_token": "jwt-sync-1",
                      "refresh_token": "ref-sync-1",
                      "expires_in": 3600,
                      "user": { "id": "{{userId}}", "email": "sync@example.com" }
                    }
                    """;
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Get && path.StartsWith("/rest/v1/user_entitlements", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""[{ "tier": "{{currentTier}}", "valid_until": null }]""", System.Text.Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Get && path.StartsWith("/rest/v1/user_profiles", StringComparison.Ordinal))
            {
                var json = $$"""
                    [{
                      "user_id": "{{userId}}",
                      "daily_calorie_goal": 2350,
                      "protein_goal_g": 150,
                      "carbs_goal_g": 240,
                      "fat_goal_g": 70,
                      "saturated_fat_goal_g": 20,
                      "sugar_goal_g": 45,
                      "salt_goal_g": 6,
                      "fibre_goal_g": 30,
                      "daily_water_goal_ml": 2500,
                      "pin_calorie_summary": true,
                      "show_foods_in_bottom_nav": true,
                      "updated_at_utc": "{{futureIso}}"
                    }]
                    """;
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Get && path.StartsWith("/rest/v1/food_log_entries", StringComparison.Ordinal))
            {
                var json = $$"""
                    [{
                      "user_id": "{{userId}}",
                      "id": "{{remoteEntryId}}",
                      "date": "{{today:yyyy-MM-dd}}",
                      "meal_slot_id": "{{MealSlot.DinnerSlotId}}",
                      "name_snapshot": "Remote Espresso",
                      "quantity_grams": 0,
                      "servings": 1,
                      "serving_label": "Quick calories",
                      "measurement_unit": "g",
                      "calories_kcal": 45,
                      "is_deleted": false,
                      "logged_at_utc": "{{futureIso}}",
                      "updated_at_utc": "{{futureIso}}"
                    }]
                    """;
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Get && (
                path.StartsWith("/rest/v1/meal_slots", StringComparison.Ordinal)
                || path.StartsWith("/rest/v1/meals", StringComparison.Ordinal)
                || path.StartsWith("/rest/v1/body_measurements", StringComparison.Ordinal)
                || path.StartsWith("/rest/v1/water_logs", StringComparison.Ordinal)
                || path.StartsWith("/rest/v1/food_items", StringComparison.Ordinal)))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("[]", System.Text.Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Post && path.StartsWith("/rest/v1/food_log_entries", StringComparison.Ordinal))
            {
                var bodyText = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? string.Empty;
                pushedFoodLogBodies.Add(bodyText);
                return new HttpResponseMessage(System.Net.HttpStatusCode.Created);
            }

            if (req.Method == HttpMethod.Post && path.StartsWith("/rest/v1/", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.Created);
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        });

        var options = new SupabaseOptions { Url = "https://example.supabase.co", PublishableKey = "sb_publishable_test_key" };
        var storage = new InMemoryKeyValueStorage();
        using var http = new HttpClient(handler);
        var auth = new SupabaseAuthService(http, options, storage);
        var catalog = new SupabaseFoodCatalogService(http, options, auth);
        var sync = new SupabasePersonalSyncService(
            http, options, auth, storage,
            profileRepo, slotRepo, mealRepo, logRepo, bodyRepo, waterRepo, foodRepo, catalog);

        Assert.True((await auth.SignInAsync("sync@example.com", "secret123")).Succeeded);

        // 1. Free tier: Cloud Sync is gated by Velocal Pro, and all local data remains completely intact!
        var freeSync = await sync.SyncNowAsync();
        Assert.False(freeSync.Succeeded);
        Assert.Contains("Velocal Pro", freeSync.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(pushedFoodLogBodies);

        // Crucial "free local forever" check: both recent and 30-day-old entries remain intact locally!
        var oldLocal = await logRepo.GetByDateAsync(oldDate);
        Assert.Single(oldLocal);
        Assert.Equal("Old Historical Lunch", oldLocal[0].NameSnapshot);

        // 2. Upgrade to Pro -> RefreshEntitlement + SyncNow pulls remote data and pushes full local history!
        currentTier = "pro";
        await auth.RefreshEntitlementAsync();
        Assert.Equal(AccountTier.Pro, auth.CurrentTier);

        pushedFoodLogBodies.Clear();
        var proSync = await sync.SyncNowAsync();
        Assert.True(proSync.Succeeded);
        Assert.Equal(2350, (await profileRepo.GetOrCreateAsync()).DailyCalorieGoal);
        Assert.Contains(await logRepo.GetByDateAsync(today), e => e.Id == remoteEntryId && e.NameSnapshot == "Remote Espresso");
        Assert.Single(pushedFoodLogBodies);
        Assert.Contains("Recent Breakfast", pushedFoodLogBodies[0]);
        Assert.Contains("Old Historical Lunch", pushedFoodLogBodies[0]);
    }

    [Fact]
    public async Task FreshBrowserSignIn_PullsAppearanceSettingsFromCloudInsteadOfOverwritingWithDefaults()
    {
        using var personalEngine = new InMemoryPersonalSqliteEngine();
        using var foodsEngine = new InMemoryFoodsSqliteEngine();
        var personalInit = new PersonalSqliteSchemaInitializer(personalEngine);
        var foodsInit = new FoodsSqliteSchemaInitializer(foodsEngine, personalEngine);

        var profileRepo = new SqliteUserProfileRepository(personalEngine, personalInit);
        var slotRepo = new SqliteMealSlotRepository(personalEngine, personalInit);
        var mealRepo = new SqliteMealRepository(personalEngine, personalInit);
        var logRepo = new SqliteFoodLogRepository(personalEngine, personalInit);
        var bodyRepo = new SqliteBodyMeasurementRepository(personalEngine, personalInit);
        var waterRepo = new SqliteWaterLogRepository(personalEngine, personalInit);
        var foodRepo = new SqliteFoodItemRepository(foodsEngine, foodsInit);

        // Fresh browser opens app before signing in -> auto-creates default profile & slots with UnixEpoch timestamp
        var initialDefault = await profileRepo.GetOrCreateAsync();
        Assert.Equal(DateTime.UnixEpoch, initialDefault.UpdatedAtUtc);

        var userId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var pastCloudTimestamp = DateTime.UtcNow.AddHours(-2).ToString("O");
        var profilePushed = false;

        var handler = new FakeHttpHandler(req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (req.Method == HttpMethod.Post && path.StartsWith("/auth/v1/token?grant_type=password", StringComparison.Ordinal))
            {
                var json = $$"""
                    {
                      "access_token": "jwt-fresh-1",
                      "refresh_token": "ref-fresh-1",
                      "expires_in": 3600,
                      "user": { "id": "{{userId}}", "email": "fresh@example.com" }
                    }
                    """;
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Get && path.StartsWith("/rest/v1/user_entitlements", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("""[{ "tier": "pro", "valid_until": null }]""", System.Text.Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Get && path.StartsWith("/rest/v1/user_profiles", StringComparison.Ordinal))
            {
                var json = $$"""
                    [{
                      "user_id": "{{userId}}",
                      "daily_calorie_goal": 2100,
                      "protein_goal_g": 140,
                      "carbs_goal_g": 200,
                      "fat_goal_g": 65,
                      "saturated_fat_goal_g": 20,
                      "sugar_goal_g": 45,
                      "salt_goal_g": 6,
                      "fibre_goal_g": 30,
                      "daily_water_goal_ml": 2500,
                      "theme_mode": 1,
                      "color_scheme": 2,
                      "unit_system": 1,
                      "pin_calorie_summary": false,
                      "summary_style": 1,
                      "show_foods_in_bottom_nav": false,
                      "updated_at_utc": "{{pastCloudTimestamp}}"
                    }]
                    """;
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Post && path.StartsWith("/rest/v1/user_profiles", StringComparison.Ordinal))
            {
                profilePushed = true;
                return new HttpResponseMessage(System.Net.HttpStatusCode.Created);
            }

            if (req.Method == HttpMethod.Get && path.StartsWith("/rest/v1/", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("[]", System.Text.Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.Created);
        });

        var options = new SupabaseOptions { Url = "https://example.supabase.co", PublishableKey = "sb_publishable_test_key" };
        var storage = new InMemoryKeyValueStorage();
        using var http = new HttpClient(handler);
        var auth = new SupabaseAuthService(http, options, storage);
        var catalog = new SupabaseFoodCatalogService(http, options, auth);
        var sync = new SupabasePersonalSyncService(
            http, options, auth, storage,
            profileRepo, slotRepo, mealRepo, logRepo, bodyRepo, waterRepo, foodRepo, catalog);

        Assert.True((await auth.SignInAsync("fresh@example.com", "secret123")).Succeeded);
        var result = await sync.SyncNowAsync();
        Assert.True(result.Succeeded);
        Assert.False(profilePushed);

        var synced = await profileRepo.GetOrCreateAsync();
        Assert.Equal(ThemeMode.Dark, synced.ThemeMode);
        Assert.Equal(ColorScheme.Purple, synced.ColorScheme);
        Assert.Equal(UnitSystem.UkImperial, synced.UnitSystem);
        Assert.False(synced.PinCalorieSummary);
        Assert.Equal(CalorieSummaryStyle.Compact, synced.SummaryStyle);
        Assert.False(synced.ShowFoodsInBottomNav);
        Assert.Equal(2100, synced.DailyCalorieGoal);
    }

    [Fact]
    public async Task SupabaseSharingService_FoodMealAndDiarySharing_WorksEndToEnd()
    {
        var ownerId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var shareId = Guid.Parse("44444444-4444-4444-4444-444444444401");
        string? storedSharedItemJson = null;

        var handler = new FakeHttpHandler(req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (req.Method == HttpMethod.Post && path.StartsWith("/auth/v1/token?grant_type=password", StringComparison.Ordinal))
            {
                var json = $$"""
                    {
                      "access_token": "jwt-share-1",
                      "refresh_token": "ref-share-1",
                      "expires_in": 3600,
                      "user": { "id": "{{ownerId}}", "email": "owner@example.com" }
                    }
                    """;
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Get && path.StartsWith("/rest/v1/user_entitlements", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("""[{ "tier": "free", "valid_until": null }]""", System.Text.Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Post && path.StartsWith("/rest/v1/shared_items", StringComparison.Ordinal))
            {
                storedSharedItemJson = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(System.Net.HttpStatusCode.Created);
            }

            if (req.Method == HttpMethod.Get && path.StartsWith("/rest/v1/shared_items", StringComparison.Ordinal))
            {
                var arr = storedSharedItemJson is null ? "[]" : $"[{storedSharedItemJson}]";
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(arr, System.Text.Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Post && path.StartsWith("/rest/v1/diary_shares", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.Created);
            }

            if (req.Method == HttpMethod.Post && path.StartsWith("/rest/v1/rpc/accept_diary_share", StringComparison.Ordinal))
            {
                var json = $$"""
                    [{
                      "id": "{{shareId}}",
                      "owner_user_id": "{{ownerId}}",
                      "owner_label": "Maciek",
                      "share_body_metrics": true,
                      "status": "accepted"
                    }]
                    """;
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Patch && path.StartsWith("/rest/v1/diary_shares", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.NoContent);
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        });

        var options = new SupabaseOptions { Url = "https://example.supabase.co", PublishableKey = "sb_publishable_test_key" };
        using var http = new HttpClient(handler);
        var auth = new SupabaseAuthService(http, options, new InMemoryKeyValueStorage());
        var sharing = new SupabaseSharingService(http, options, auth);

        Assert.True((await auth.SignInAsync("owner@example.com", "secret123")).Succeeded);

        // 1. Share a custom food and look it back up by code
        var food = new FoodItem
        {
            Name = "Homemade Granola",
            Brand = "Kitchen",
            MeasurementUnit = "g",
            ServingSizeG = 50,
            ServingDescription = "1 bowl (50g)",
            CaloriesPer100G = 420,
            ProteinPer100G = 12,
            CarbsPer100G = 58,
            FatPer100G = 14
        };
        var shareFood = await sharing.ShareFoodAsync(food);
        Assert.True(shareFood.Succeeded);
        Assert.StartsWith("FOOD-", shareFood.ShareCode);

        var preview = await sharing.LookupSharedItemAsync(shareFood.ShareCode!);
        Assert.NotNull(preview);
        Assert.Equal("food", preview!.ItemType);
        Assert.Equal("Homemade Granola", preview.Food!.Name);
        Assert.Equal(420, preview.Food.CaloriesPer100G);
        Assert.Equal(FoodSource.Custom, preview.Food.Source);

        // 2. Create, accept, and revoke a read-only diary share
        var invite = await sharing.CreateDiaryInviteAsync("Maciek", shareBodyMetrics: true);
        Assert.True(invite.Succeeded);
        Assert.StartsWith("DIARY-", invite.Share!.InviteCode);

        var accepted = await sharing.AcceptDiaryInviteAsync(invite.Share.InviteCode);
        Assert.True(accepted.Succeeded);
        Assert.Equal("Maciek", accepted.Share!.OwnerLabel);
        Assert.True(accepted.Share.ShareBodyMetrics);

        Assert.True(await sharing.RevokeDiaryShareAsync(shareId));
    }

    [Fact]
    public async Task FirstLoginMerge_DetectsLocalData_SkipsWhenEmptyOrSameAccount_AndSupportsCloudOnlyReplace()
    {
        using var personalEngine = new InMemoryPersonalSqliteEngine();
        using var foodsEngine = new InMemoryFoodsSqliteEngine();
        var personalInit = new PersonalSqliteSchemaInitializer(personalEngine);
        var foodsInit = new FoodsSqliteSchemaInitializer(foodsEngine, personalEngine);

        var profileRepo = new SqliteUserProfileRepository(personalEngine, personalInit);
        var slotRepo = new SqliteMealSlotRepository(personalEngine, personalInit);
        var mealRepo = new SqliteMealRepository(personalEngine, personalInit);
        var logRepo = new SqliteFoodLogRepository(personalEngine, personalInit);
        var bodyRepo = new SqliteBodyMeasurementRepository(personalEngine, personalInit);
        var waterRepo = new SqliteWaterLogRepository(personalEngine, personalInit);
        var foodRepo = new SqliteFoodItemRepository(foodsEngine, foodsInit);
        var backupService = new SqliteBackupService(personalEngine, personalInit, foodsEngine, foodsInit);
        var diary = new DiaryService(logRepo, bodyRepo, profileRepo);

        var userA = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var userB = Guid.Parse("bbbbbbbb-bbbb-cccc-dddd-eeeeeeeeeeee");
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var cloudEntryId = Guid.Parse("55555555-5555-5555-5555-555555555501");

        var handler = new FakeHttpHandler(req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (req.Method == HttpMethod.Post && path.StartsWith("/auth/v1/token?grant_type=password", StringComparison.Ordinal))
            {
                var json = $$"""
                    {
                      "access_token": "jwt-merge-1",
                      "refresh_token": "ref-merge-1",
                      "expires_in": 3600,
                      "user": { "id": "{{userA}}", "email": "a@example.com" }
                    }
                    """;
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Get && path.StartsWith("/rest/v1/user_entitlements", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("""[{ "tier": "pro", "valid_until": null }]""", System.Text.Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Get && path.StartsWith("/rest/v1/food_log_entries", StringComparison.Ordinal))
            {
                var json = $$"""
                    [{
                      "user_id": "{{userA}}",
                      "id": "{{cloudEntryId}}",
                      "date": "{{today:yyyy-MM-dd}}",
                      "meal_slot_id": "{{MealSlot.LunchSlotId}}",
                      "name_snapshot": "Cloud Salad",
                      "quantity_grams": 0,
                      "servings": 1,
                      "serving_label": "Quick calories",
                      "measurement_unit": "g",
                      "calories_kcal": 400,
                      "is_deleted": false,
                      "logged_at_utc": "{{DateTime.UtcNow:O}}",
                      "updated_at_utc": "{{DateTime.UtcNow:O}}"
                    }]
                    """;
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Get && path.StartsWith("/rest/v1/", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("[]", System.Text.Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.Created);
        });

        var options = new SupabaseOptions { Url = "https://example.supabase.co", PublishableKey = "sb_publishable_test_key" };
        var storage = new InMemoryKeyValueStorage();
        using var http = new HttpClient(handler);
        var auth = new SupabaseAuthService(http, options, storage);
        var catalog = new SupabaseFoodCatalogService(http, options, auth);
        var sync = new SupabasePersonalSyncService(
            http, options, auth, storage,
            profileRepo, slotRepo, mealRepo, logRepo, bodyRepo, waterRepo, foodRepo, catalog, backupService);

        // 1. Fresh empty device -> no merge prompt needed
        var emptySummary = await sync.InspectLocalDataForMergeAsync(userA);
        Assert.False(emptySummary.NeedsMergePrompt);

        // 2. Add local guest data -> merge prompt IS triggered with accurate counts
        await diary.LogQuickCaloriesAsync(today, MealSlot.BreakfastSlotId, 250, "Local Guest Toast");
        await foodRepo.UpsertAsync(new FoodItem { Name = "Guest Custom Food", Source = FoodSource.Custom, CaloriesPer100G = 150 });
        var withLocalData = await sync.InspectLocalDataForMergeAsync(userA);
        Assert.True(withLocalData.NeedsMergePrompt);
        Assert.Equal(1, withLocalData.FoodLogCount);
        Assert.Equal(1, withLocalData.CustomFoodCount);

        // 3. Sign in and choose "Use Cloud Data Only" -> clears local guest data and pulls only cloud data
        Assert.True((await auth.SignInAsync("a@example.com", "secret123")).Succeeded);
        var replaceRes = await sync.ReplaceLocalWithCloudAsync();
        Assert.True(replaceRes.Succeeded);

        var entriesAfterReplace = await logRepo.GetByDateAsync(today);
        Assert.Single(entriesAfterReplace);
        Assert.Equal("Cloud Salad", entriesAfterReplace[0].NameSnapshot);
        Assert.Empty(await foodRepo.GetBySourceAsync(FoodSource.Custom));

        // 4. Re-signing into the SAME account (userA) skips prompt; switching to a DIFFERENT account (userB) prompts!
        Assert.False((await sync.InspectLocalDataForMergeAsync(userA)).NeedsMergePrompt);
        Assert.True((await sync.InspectLocalDataForMergeAsync(userB)).NeedsMergePrompt);
    }

    [Fact]
    public async Task ErrorLogService_SanitizesSqlErrors_LogsToSupabase_AndAttachesLatestErrorToProblemReport()
    {
        // Sanitizer replaces SQL/Postgres jargon with friendly fallback while keeping clean user messages intact
        Assert.Equal(
            "Friendly fallback",
            SupabaseErrorLogService.SanitizeUserError("column reference \"status\" is ambiguous", "Friendly fallback"));
        Assert.Equal(
            "You cannot accept your own diary invite.",
            SupabaseErrorLogService.SanitizeUserError("You cannot accept your own diary invite.", "Friendly fallback"));

        string? loggedErrorBody = null;
        string? submittedReportBody = null;
        var handler = new FakeHttpHandler(req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (req.Method == HttpMethod.Post && path.StartsWith("/rest/v1/app_errors", StringComparison.Ordinal))
            {
                loggedErrorBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(System.Net.HttpStatusCode.Created);
            }

            if (req.Method == HttpMethod.Post && path.StartsWith("/rest/v1/problem_reports", StringComparison.Ordinal))
            {
                submittedReportBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(System.Net.HttpStatusCode.Created);
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        });

        var options = new SupabaseOptions { Url = "https://example.supabase.co", PublishableKey = "sb_publishable_test_key" };
        using var http = new HttpClient(handler);
        var auth = new SupabaseAuthService(http, options, new InMemoryKeyValueStorage());
        var errorLog = new SupabaseErrorLogService(http, options, auth);

        await errorLog.LogErrorAsync("Sharing.AcceptInvite", "column reference \"status\" is ambiguous", "HTTP 400");
        Assert.NotNull(errorLog.LatestError);
        Assert.NotNull(loggedErrorBody);
        Assert.Contains("Sharing.AcceptInvite", loggedErrorBody);
        Assert.Contains("ambiguous", loggedErrorBody);

        var report = await errorLog.SubmitProblemReportAsync("Tried sharing my diary with myself.", "me@example.com", includeLatestError: true);
        Assert.True(report.Succeeded);
        Assert.NotNull(submittedReportBody);
        Assert.Contains("Tried sharing my diary with myself.", submittedReportBody);
        Assert.Contains("me@example.com", submittedReportBody);
        Assert.Contains("ambiguous", submittedReportBody);
        Assert.Contains(AppInfo.Version, submittedReportBody);
    }

    [Fact]
    public async Task CopySingleMealSlot_CopiesOnlySelectedSlotToTargetDateAndSlot()
    {
        using var personalEngine = new InMemoryPersonalSqliteEngine();
        var personalInit = new PersonalSqliteSchemaInitializer(personalEngine);
        var profileRepo = new SqliteUserProfileRepository(personalEngine, personalInit);
        var slotRepo = new SqliteMealSlotRepository(personalEngine, personalInit);
        var logRepo = new SqliteFoodLogRepository(personalEngine, personalInit);
        var bodyRepo = new SqliteBodyMeasurementRepository(personalEngine, personalInit);
        var diary = new DiaryService(logRepo, bodyRepo, profileRepo);

        var foodSlots = (await slotRepo.GetAllAsync()).Where(s => !s.IsWaterTracker).ToList();
        var breakfast = foodSlots[0];
        var lunch = foodSlots[1];
        var day1 = new DateOnly(2026, 12, 1);
        var day2 = new DateOnly(2026, 12, 2);

        await diary.LogQuickCaloriesAsync(day1, breakfast.Id, 320, "Oatmeal");
        await diary.LogQuickCaloriesAsync(day1, lunch.Id, 600, "Chicken Wrap");

        var copied = await diary.CopyEntriesFromDateAsync(day1, day2, onlySlotId: breakfast.Id, targetSlotId: lunch.Id);
        Assert.Equal(1, copied);

        var day2Entries = await logRepo.GetByDateAsync(day2);
        Assert.Single(day2Entries);
        Assert.Equal("Oatmeal", day2Entries[0].NameSnapshot);
        Assert.Equal(lunch.Id, day2Entries[0].MealSlotId);
        Assert.Equal(320, day2Entries[0].CaloriesKcal);
    }

    [Fact]
    public async Task CsvExportService_ExportsEscapedDiaryAndBodyMetricsCsv()
    {
        using var personalEngine = new InMemoryPersonalSqliteEngine();
        var personalInit = new PersonalSqliteSchemaInitializer(personalEngine);
        var profileRepo = new SqliteUserProfileRepository(personalEngine, personalInit);
        var slotRepo = new SqliteMealSlotRepository(personalEngine, personalInit);
        var logRepo = new SqliteFoodLogRepository(personalEngine, personalInit);
        var bodyRepo = new SqliteBodyMeasurementRepository(personalEngine, personalInit);
        var diary = new DiaryService(logRepo, bodyRepo, profileRepo);
        var csv = new CsvExportService(logRepo, slotRepo, bodyRepo);

        var breakfast = (await slotRepo.GetAllAsync()).First(s => !s.IsWaterTracker);
        await diary.LogQuickCaloriesAsync(new DateOnly(2026, 12, 3), breakfast.Id, 450, "Toast, Eggs & \"Jam\"");
        await diary.SaveBodyMeasurementAsync(new BodyMeasurement
        {
            Date = new DateOnly(2026, 12, 3),
            WeightKg = 78.4,
            HeightCm = 180,
            Notes = "Morning, fasted"
        });

        var diaryCsv = System.Text.Encoding.UTF8.GetString(await csv.ExportDiaryCsvAsync());
        Assert.Contains("Date,Meal,Item,Brand,Quantity,Unit,Servings,CaloriesKcal", diaryCsv);
        Assert.Contains("2026-12-03", diaryCsv);
        Assert.Contains("\"Toast, Eggs & \"\"Jam\"\"\"", diaryCsv);
        Assert.Contains("450", diaryCsv);

        var bodyCsv = System.Text.Encoding.UTF8.GetString(await csv.ExportBodyMetricsCsvAsync());
        Assert.Contains("Date,WeightKg,HeightCm,NeckCm,WaistCm,HipCm,ManualBodyFatPercent,ComputedBodyFatPercent,ComputedBmi,Notes", bodyCsv);
        Assert.Contains("2026-12-03,78.4,180", bodyCsv);
        Assert.Contains("\"Morning, fasted\"", bodyCsv);
    }

    [Fact]
    public async Task NavigationButtonPlacements_PersistAndEnforceTopLeftAndBottomMenuLimits()
    {
        using var personalEngine = new InMemoryPersonalSqliteEngine();
        var personalInit = new PersonalSqliteSchemaInitializer(personalEngine);
        var profileRepo = new SqliteUserProfileRepository(personalEngine, personalInit);

        var profile = await profileRepo.GetOrCreateAsync();
        Assert.Equal(NavButtonPlacement.TopLeft, profile.SettingsButtonPlacement);
        Assert.Equal(NavButtonPlacement.TopRight, profile.CalendarButtonPlacement);
        Assert.Equal(3, profile.BottomNavItemCount);

        // Moving Settings to TopRight and Calendar to TopLeft is valid (TopLeft has 1 button)
        profile.SettingsButtonPlacement = NavButtonPlacement.TopRight;
        profile.CalendarButtonPlacement = NavButtonPlacement.TopLeft;
        await profileRepo.SaveAsync(profile);

        var reloaded = await profileRepo.GetOrCreateAsync();
        Assert.Equal(NavButtonPlacement.TopRight, reloaded.SettingsButtonPlacement);
        Assert.Equal(NavButtonPlacement.TopLeft, reloaded.CalendarButtonPlacement);

        // Attempting to put both Settings and Calendar in TopLeft normalizes Calendar to TopRight
        reloaded.SettingsButtonPlacement = NavButtonPlacement.TopLeft;
        reloaded.CalendarButtonPlacement = NavButtonPlacement.TopLeft;
        reloaded.NormalizeNavigationLayout();
        Assert.Equal(NavButtonPlacement.TopLeft, reloaded.SettingsButtonPlacement);
        Assert.Equal(NavButtonPlacement.TopRight, reloaded.CalendarButtonPlacement);

        // Attempting to put Foods + Settings + Calendar all in BottomMenu (5 items) caps at 4
        reloaded.ShowFoodsInBottomNav = true;
        reloaded.SettingsButtonPlacement = NavButtonPlacement.BottomMenu;
        reloaded.CalendarButtonPlacement = NavButtonPlacement.BottomMenu;
        reloaded.NormalizeNavigationLayout();
        Assert.Equal(4, reloaded.BottomNavItemCount);
        Assert.Equal(NavButtonPlacement.BottomMenu, reloaded.SettingsButtonPlacement);
        Assert.Equal(NavButtonPlacement.TopRight, reloaded.CalendarButtonPlacement);

        // Calendar can be hidden, but Settings can never be hidden
        reloaded.CalendarButtonPlacement = NavButtonPlacement.Hidden;
        reloaded.SettingsButtonPlacement = NavButtonPlacement.Hidden;
        await profileRepo.SaveAsync(reloaded);

        var reloaded2 = await profileRepo.GetOrCreateAsync();
        Assert.Equal(NavButtonPlacement.Hidden, reloaded2.CalendarButtonPlacement);
        Assert.Equal(NavButtonPlacement.TopLeft, reloaded2.SettingsButtonPlacement);

        // Title alignment, bottom nav icon size, and accessibility preferences persist cleanly
        reloaded2.PageTitleAlignment = PageTitleAlignment.Center;
        reloaded2.BottomNavIconSize = BottomNavIconSize.Large;
        reloaded2.TextScale = TextScale.ExtraLarge;
        reloaded2.HighContrast = true;
        reloaded2.ReduceMotion = true;
        await profileRepo.SaveAsync(reloaded2);

        var reloaded3 = await profileRepo.GetOrCreateAsync();
        Assert.Equal(PageTitleAlignment.Center, reloaded3.PageTitleAlignment);
        Assert.Equal(BottomNavIconSize.Large, reloaded3.BottomNavIconSize);
        Assert.Equal(TextScale.ExtraLarge, reloaded3.TextScale);
        Assert.True(reloaded3.HighContrast);
        Assert.True(reloaded3.ReduceMotion);
    }

    [Fact]
    public async Task SeasonalThemes_ResolveHolidaysSeasonsAndPersistInSqlite()
    {
        // Off returns None
        Assert.Equal(SeasonalTheme.None, SeasonalThemeResolver.Resolve(SeasonalThemeMode.Off, SeasonalTheme.Christmas, new DateOnly(2026, 12, 25)));

        // Manual returns chosen theme regardless of date
        Assert.Equal(SeasonalTheme.Halloween, SeasonalThemeResolver.Resolve(SeasonalThemeMode.Manual, SeasonalTheme.Halloween, new DateOnly(2026, 7, 15)));

        // SeasonsOnly resolves meteorological seasons
        Assert.Equal(SeasonalTheme.Spring, SeasonalThemeResolver.Resolve(SeasonalThemeMode.SeasonsOnly, SeasonalTheme.None, new DateOnly(2026, 4, 5)));
        Assert.Equal(SeasonalTheme.Summer, SeasonalThemeResolver.Resolve(SeasonalThemeMode.SeasonsOnly, SeasonalTheme.None, new DateOnly(2026, 7, 10)));
        Assert.Equal(SeasonalTheme.Autumn, SeasonalThemeResolver.Resolve(SeasonalThemeMode.SeasonsOnly, SeasonalTheme.None, new DateOnly(2026, 10, 31)));
        Assert.Equal(SeasonalTheme.Winter, SeasonalThemeResolver.Resolve(SeasonalThemeMode.SeasonsOnly, SeasonalTheme.None, new DateOnly(2026, 12, 25)));

        // AllSeasonal resolves holidays + falls back to season in between
        Assert.Equal(SeasonalTheme.Christmas, SeasonalThemeResolver.Resolve(SeasonalThemeMode.AllSeasonal, SeasonalTheme.None, new DateOnly(2026, 12, 5)));
        Assert.Equal(SeasonalTheme.NewYear, SeasonalThemeResolver.Resolve(SeasonalThemeMode.AllSeasonal, SeasonalTheme.None, new DateOnly(2026, 12, 31)));
        Assert.Equal(SeasonalTheme.NewYear, SeasonalThemeResolver.Resolve(SeasonalThemeMode.AllSeasonal, SeasonalTheme.None, new DateOnly(2027, 1, 2)));
        Assert.Equal(SeasonalTheme.Valentines, SeasonalThemeResolver.Resolve(SeasonalThemeMode.AllSeasonal, SeasonalTheme.None, new DateOnly(2026, 2, 14)));
        Assert.Equal(new DateOnly(2026, 4, 5), SeasonalThemeResolver.GetEasterSunday(2026));
        Assert.Equal(SeasonalTheme.Easter, SeasonalThemeResolver.Resolve(SeasonalThemeMode.AllSeasonal, SeasonalTheme.None, new DateOnly(2026, 4, 5)));
        Assert.Equal(SeasonalTheme.Halloween, SeasonalThemeResolver.Resolve(SeasonalThemeMode.AllSeasonal, SeasonalTheme.None, new DateOnly(2026, 10, 31)));
        Assert.Equal(SeasonalTheme.Summer, SeasonalThemeResolver.Resolve(SeasonalThemeMode.AllSeasonal, SeasonalTheme.None, new DateOnly(2026, 7, 20)));

        // SQLite persistence
        using var personalEngine = new InMemoryPersonalSqliteEngine();
        var personalInit = new PersonalSqliteSchemaInitializer(personalEngine);
        var profileRepo = new SqliteUserProfileRepository(personalEngine, personalInit);

        var profile = await profileRepo.GetOrCreateAsync();
        Assert.Equal(SeasonalThemeMode.Off, profile.SeasonalThemeMode);
        profile.SeasonalThemeMode = SeasonalThemeMode.AllSeasonal;
        profile.ManualSeasonalTheme = SeasonalTheme.Christmas;
        await profileRepo.SaveAsync(profile);

        var reloaded = await profileRepo.GetOrCreateAsync();
        Assert.Equal(SeasonalThemeMode.AllSeasonal, reloaded.SeasonalThemeMode);
        Assert.Equal(SeasonalTheme.Christmas, reloaded.ManualSeasonalTheme);
        Assert.Equal(DiaryQuickAddStyle.FloatingButton, reloaded.DiaryQuickAddStyle);
        Assert.False(reloaded.ShowFoodImages);

        reloaded.DiaryQuickAddStyle = DiaryQuickAddStyle.Both;
        reloaded.ShowFoodImages = true;
        await profileRepo.SaveAsync(reloaded);

        var reloaded2 = await profileRepo.GetOrCreateAsync();
        Assert.Equal(DiaryQuickAddStyle.Both, reloaded2.DiaryQuickAddStyle);
        Assert.True(reloaded2.ShowFoodImages);

        // FoodItem.ImageUrl persists in foods.sqlite and is preserved on update when null
        using var foodsEngine = new InMemoryFoodsSqliteEngine();
        var foodsInit = new FoodsSqliteSchemaInitializer(foodsEngine, personalEngine);
        var foodRepo = new SqliteFoodItemRepository(foodsEngine, foodsInit);

        var food = await foodRepo.UpsertAsync(new FoodItem
        {
            Name = "Greek Yogurt",
            ImageUrl = "https://images.openfoodfacts.org/images/products/test/front_en.200.jpg",
            CaloriesPer100G = 95
        });
        var loadedFood = await foodRepo.GetByIdAsync(food.Id);
        Assert.Equal("https://images.openfoodfacts.org/images/products/test/front_en.200.jpg", loadedFood!.ImageUrl);
    }

    [Fact]
    public void WebAccessPolicy_EnforcesWebSignIn_AllowsTwaGuest_AndSanitizesReturnUrls()
    {
        // Unauthenticated browser user hitting /app directly must go through landing page sign-in / guest button
        Assert.False(WebAccessPolicy.CanAccessApp(false, false, false, "https://example.com/app"));
        Assert.False(WebAccessPolicy.CanAccessApp(false, false, false, "https://example.com/app/settings?invite=ABC123"));

        // Signed-in web user is allowed
        Assert.True(WebAccessPolicy.CanAccessApp(true, false, false, "https://example.com/app"));

        // Android TWA / installed Home Screen PWA / native MAUI is always allowed straight into /app (Guest Mode)
        Assert.True(WebAccessPolicy.CanAccessApp(false, true, false, "https://example.com/app"));

        // Browser user who explicitly clicked "Continue as Guest (Local Only)" is allowed
        Assert.True(WebAccessPolicy.CanAccessApp(false, false, true, "https://example.com/app"));

        // Public shared food/meal snapshot links (?import=...) open directly without blocking
        Assert.True(WebAccessPolicy.CanAccessApp(false, false, false, "https://example.com/app/foods?import=MEAL42"));

        // Valid internal return URLs are preserved cleanly
        Assert.Equal("app", WebAccessPolicy.SanitizeReturnUrl("/app"));
        Assert.Equal("app/settings?invite=XYZ999", WebAccessPolicy.SanitizeReturnUrl("app/settings?invite=XYZ999"));
        Assert.Equal("app/foods?import=CODE1", WebAccessPolicy.SanitizeReturnUrl("/app/foods?import=CODE1"));
        Assert.Equal("foods?import=CODE1", WebAccessPolicy.SanitizeReturnUrl("foods?import=CODE1"));
        Assert.Equal("progress", WebAccessPolicy.SanitizeReturnUrl("/progress"));

        // Open-redirect and invalid paths are safely rejected
        Assert.Null(WebAccessPolicy.SanitizeReturnUrl("https://evil.example/phish"));
        Assert.Null(WebAccessPolicy.SanitizeReturnUrl("//evil.example/app"));
        Assert.Null(WebAccessPolicy.SanitizeReturnUrl("javascript:alert(1)"));
        Assert.Null(WebAccessPolicy.SanitizeReturnUrl("app-evil.com"));
        Assert.Null(WebAccessPolicy.SanitizeReturnUrl(""));
    }

    [Fact]
    public void CustomFood_PerServingToPer100Conversion_LogsExactServingCalories()
    {
        // White Coffee: 350 ml serving = 50 kcal -> stored per 100ml as (50 / 350) * 100
        const double servingSizeMl = 350.0;
        const double kcalPerServing = 50.0;
        const double proteinPerServing = 2.8;
        const double carbsPerServing = 4.2;
        const double fatPerServing = 2.1;

        var food = new FoodItem
        {
            Name = "White Coffee",
            ServingDescription = "1 mug",
            ServingSizeG = servingSizeMl,
            MeasurementUnit = "ml",
            CaloriesPer100G = kcalPerServing / servingSizeMl * 100.0,
            ProteinPer100G = proteinPerServing / servingSizeMl * 100.0,
            CarbsPer100G = carbsPerServing / servingSizeMl * 100.0,
            FatPer100G = fatPerServing / servingSizeMl * 100.0
        };

        // Logging 1 serving (350ml) must calculate back to exactly 50 kcal
        var loggedOneServing = food.NutrientsForGrams(350.0);
        Assert.Equal(50.0, loggedOneServing.CaloriesKcal, precision: 2);
        Assert.Equal(2.8, loggedOneServing.ProteinG, precision: 2);
        Assert.Equal(4.2, loggedOneServing.CarbsG, precision: 2);
        Assert.Equal(2.1, loggedOneServing.FatG, precision: 2);

        // Logging 0.5 servings (175ml) yields exactly 25 kcal
        var loggedHalfServing = food.NutrientsForGrams(175.0);
        Assert.Equal(25.0, loggedHalfServing.CaloriesKcal, precision: 2);
    }

    [Fact]
    public void ProFeatureGate_SeparatesFreeAndProFeaturesCleanly()
    {
        // Guest & Free users are blocked from Pro features
        foreach (var feature in Enum.GetValues<ProFeature>())
        {
            Assert.False(ProFeatureGate.HasAccess(AccountTier.Guest, feature));
            Assert.False(ProFeatureGate.HasAccess(AccountTier.Free, feature));
            Assert.True(ProFeatureGate.HasAccess(AccountTier.Pro, feature));
        }

        // 14D and 30D analytics are Free; 90D and All-Time (0) require Pro
        Assert.True(ProFeatureGate.CanUseAnalyticsPeriod(AccountTier.Guest, 14));
        Assert.True(ProFeatureGate.CanUseAnalyticsPeriod(AccountTier.Free, 30));
        Assert.False(ProFeatureGate.CanUseAnalyticsPeriod(AccountTier.Free, 90));
        Assert.False(ProFeatureGate.CanUseAnalyticsPeriod(AccountTier.Free, 0));
        Assert.True(ProFeatureGate.CanUseAnalyticsPeriod(AccountTier.Pro, 90));
        Assert.True(ProFeatureGate.CanUseAnalyticsPeriod(AccountTier.Pro, 0));

        // Royal Blue is Free; other 7 palettes require Pro
        Assert.True(ProFeatureGate.CanUseColorScheme(AccountTier.Guest, ColorScheme.RoyalBlue));
        Assert.False(ProFeatureGate.CanUseColorScheme(AccountTier.Free, ColorScheme.Indigo));
        Assert.True(ProFeatureGate.CanUseColorScheme(AccountTier.Pro, ColorScheme.Indigo));
    }

    [Fact]
    public void AdaptiveCoachingCalculator_HandlesInsufficientData_AndComputesAdaptiveTarget()
    {
        var today = new DateOnly(2026, 12, 17);
        var profile = new UserProfile
        {
            DailyCalorieGoal = 2000,
            GoalWeightKg = 75.0,
            WeeklyWeightChangeKg = 0.5 // wants -0.5 kg/wk
        };

        // Insufficient data: only 3 food days and 1 weigh-in
        var fewLogs = Enumerable.Range(0, 3).Select(i => new FoodLogEntry
        {
            Date = today.AddDays(-i),
            CaloriesKcal = 1950
        }).ToList();
        var oneWeighIn = new List<BodyMeasurement>
        {
            new() { Date = today, WeightKg = 80.0 }
        };

        var early = AdaptiveCoachingCalculator.Evaluate(profile, fewLogs, oneWeighIn, today);
        Assert.False(early.HasEnoughData);
        Assert.Equal(3, early.LoggedFoodDays);
        Assert.Equal(1, early.WeighInCount);

        // Full 14 days of 2000 kcal/day where user lost 1.0 kg/wk (faster than 0.5 kg/wk target!)
        // True TDEE = 2000 - (-1.0 * 7700 / 7) = 3100 kcal/day -> target for -0.5 kg/wk = 2550 kcal/day
        // Guardrail caps single check-in increase to +300 kcal => 2300 kcal/day
        var twoWeeksLogs = Enumerable.Range(0, 14).Select(i => new FoodLogEntry
        {
            Date = today.AddDays(-i),
            CaloriesKcal = 2000
        }).ToList();
        var fastLossWeighIns = new List<BodyMeasurement>
        {
            new() { Date = today.AddDays(-14), WeightKg = 82.0 },
            new() { Date = today.AddDays(-7), WeightKg = 81.0 },
            new() { Date = today, WeightKg = 80.0 }
        };

        var fastLoss = AdaptiveCoachingCalculator.Evaluate(profile, twoWeeksLogs, fastLossWeighIns, today);
        Assert.True(fastLoss.HasEnoughData);
        Assert.Equal(2000, fastLoss.AverageDailyIntakeKcal);
        Assert.Equal(-1.0, fastLoss.ObservedWeeklyChangeKg);
        Assert.Equal(3100, fastLoss.EstimatedAdaptiveTdeeKcal);
        Assert.Equal(2300, fastLoss.RecommendedDailyKcal); // capped at +300 kcal/check-in
    }
}
