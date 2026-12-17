using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using CalorieTracker.Domain.Enums;
using CalorieTracker.Domain.Models;
using CalorieTracker.Domain.Repositories;

namespace CalorieTracker.Services;

public sealed record SyncResult(bool Succeeded, int PulledCount, int PushedCount, string Message);

public sealed record LocalDataSummary(
    bool NeedsMergePrompt,
    int FoodLogCount,
    int BodyMeasurementCount,
    int MealCount,
    int CustomFoodCount,
    bool HasCustomSettings);

public interface IPersonalSyncService
{
    bool IsSyncing { get; }
    DateTime? LastSyncedAtUtc { get; }
    string? LastSyncSummary { get; }
    event Action? SyncStateChanged;

    Task<LocalDataSummary> InspectLocalDataForMergeAsync(Guid targetUserId, CancellationToken ct = default);
    Task<SyncResult> ReplaceLocalWithCloudAsync(CancellationToken ct = default);
    Task<SyncResult> SyncNowAsync(CancellationToken ct = default);
    void RequestBackgroundSync();
}

public sealed class SupabasePersonalSyncService : IPersonalSyncService, IDisposable
{
    private const string LastSyncKey = "ct.supabase.lastsync.v1";
    private const string LastSyncUserKey = "ct.supabase.lastsync.userid.v1";

    private readonly HttpClient _http;
    private readonly SupabaseOptions _options;
    private readonly IAuthService _auth;
    private readonly IKeyValueStorage _storage;
    private readonly IUserProfileRepository _profileRepo;
    private readonly IMealSlotRepository _slotRepo;
    private readonly IMealRepository _mealRepo;
    private readonly IFoodLogRepository _logRepo;
    private readonly IBodyMeasurementRepository _bodyRepo;
    private readonly IWaterLogRepository _waterRepo;
    private readonly IFoodItemRepository _foodRepo;
    private readonly ISupabaseFoodCatalogService _cloudCatalog;
    private readonly IDatabaseBackupService? _backupService;
    private readonly IErrorLogService? _errorLog;

    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private CancellationTokenSource? _debounceCts;

    public bool IsSyncing { get; private set; }
    public DateTime? LastSyncedAtUtc { get; private set; }
    public string? LastSyncSummary { get; private set; }

    public event Action? SyncStateChanged;

    public SupabasePersonalSyncService(
        HttpClient http,
        SupabaseOptions options,
        IAuthService auth,
        IKeyValueStorage storage,
        IUserProfileRepository profileRepo,
        IMealSlotRepository slotRepo,
        IMealRepository mealRepo,
        IFoodLogRepository logRepo,
        IBodyMeasurementRepository bodyRepo,
        IWaterLogRepository waterRepo,
        IFoodItemRepository foodRepo,
        ISupabaseFoodCatalogService cloudCatalog,
        IDatabaseBackupService? backupService = null,
        IErrorLogService? errorLog = null)
    {
        _http = http;
        _options = options;
        _auth = auth;
        _storage = storage;
        _profileRepo = profileRepo;
        _slotRepo = slotRepo;
        _mealRepo = mealRepo;
        _logRepo = logRepo;
        _bodyRepo = bodyRepo;
        _waterRepo = waterRepo;
        _foodRepo = foodRepo;
        _cloudCatalog = cloudCatalog;
        _backupService = backupService;
        _errorLog = errorLog;
    }

    public async Task<LocalDataSummary> InspectLocalDataForMergeAsync(Guid targetUserId, CancellationToken ct = default)
    {
        var lastUserRaw = await _storage.GetAsync(LastSyncUserKey, ct);
        if (Guid.TryParse(lastUserRaw, out var lastUserId) && lastUserId == targetUserId)
        {
            return new LocalDataSummary(false, 0, 0, 0, 0, false);
        }

        var profile = await _profileRepo.GetOrCreateAsync(ct);
        var hasCustomSettings = profile.UpdatedAtUtc > DateTime.UnixEpoch.AddSeconds(1);

        var logs = (await _logRepo.GetAllForSyncAsync(null, ct)).Count(e => !e.IsDeleted);
        var body = (await _bodyRepo.GetAllForSyncAsync(null, ct)).Count(m => !m.IsDeleted);
        var meals = (await _mealRepo.GetAllAsync(ct)).Count;
        var customFoods = (await _foodRepo.GetBySourceAsync(FoodSource.Custom, null, 500, ct)).Count;
        var waterNonZero = (await _waterRepo.GetAllForSyncAsync(null, ct)).Any(w => w.AmountMl > 0);

        var hasAnyLocalData = hasCustomSettings || logs > 0 || body > 0 || meals > 0 || customFoods > 0 || waterNonZero;
        return new LocalDataSummary(hasAnyLocalData, logs, body, meals, customFoods, hasCustomSettings);
    }

    public async Task<SyncResult> ReplaceLocalWithCloudAsync(CancellationToken ct = default)
    {
        if (!_options.IsConfigured)
            return new SyncResult(false, 0, 0, "Cloud sync is not configured.");
        if (!_auth.IsAuthenticated || _auth.CurrentSession is null)
            return new SyncResult(false, 0, 0, "Sign in to restore cloud data.");
        if (!ProFeatureGate.HasAccess(_auth.CurrentTier, ProFeature.CloudSync))
            return new SyncResult(false, 0, 0, "Cross-device cloud sync is included with Velocal Pro.");
        if (_backupService is null)
            return new SyncResult(false, 0, 0, "Local reset service is unavailable.");

        await _backupService.ClearLocalPersonalAndCustomDataAsync(ct);
        return await SyncNowAsync(ct);
    }

    public void RequestBackgroundSync()
    {
        if (!_options.IsConfigured || !_auth.IsAuthenticated || !ProFeatureGate.HasAccess(_auth.CurrentTier, ProFeature.CloudSync)) return;

        _debounceCts?.Cancel();
        _debounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _debounceCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2500, cts.Token);
                if (!cts.Token.IsCancellationRequested)
                {
                    await SyncNowAsync(cts.Token);
                }
            }
            catch (OperationCanceledException)
            {
                // coalesced by a newer edit
            }
            catch
            {
                // background sync is best-effort
            }
        });
    }

    public async Task<SyncResult> SyncNowAsync(CancellationToken ct = default)
    {
        if (!_options.IsConfigured)
            return new SyncResult(false, 0, 0, "Cloud sync is not configured.");
        if (!_auth.IsAuthenticated || _auth.CurrentSession is null)
            return new SyncResult(false, 0, 0, "Sign in to sync your data.");
        if (!ProFeatureGate.HasAccess(_auth.CurrentTier, ProFeature.CloudSync))
            return new SyncResult(false, 0, 0, "Cross-device cloud sync is included with Velocal Pro.");

        await _syncLock.WaitAsync(ct);
        IsSyncing = true;
        NotifyChanged();

        try
        {
            if (LastSyncedAtUtc is null)
            {
                var rawLast = await _storage.GetAsync(LastSyncKey, ct);
                if (DateTime.TryParse(rawLast, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedLast))
                    LastSyncedAtUtc = parsedLast.ToUniversalTime();
            }

            var session = _auth.CurrentSession;
            if (session is null)
                return new SyncResult(false, 0, 0, "Sign in to sync your data.");

            var userId = session.UserId;
            DateOnly? historyCutoff = _auth.CurrentTier == AccountTier.Pro
                ? null
                : DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-14);

            var pulled = 0;
            var pushed = 0;

            var p1 = await SyncProfileAsync(userId, ct);
            pulled += p1.Pulled; pushed += p1.Pushed;

            var p2 = await SyncMealSlotsAsync(userId, ct);
            pulled += p2.Pulled; pushed += p2.Pushed;

            var p3 = await SyncMealsAsync(userId, ct);
            pulled += p3.Pulled; pushed += p3.Pushed;

            var p4 = await SyncFoodLogsAsync(userId, historyCutoff, ct);
            pulled += p4.Pulled; pushed += p4.Pushed;

            var p5 = await SyncBodyMeasurementsAsync(userId, historyCutoff, ct);
            pulled += p5.Pulled; pushed += p5.Pushed;

            var p6 = await SyncWaterLogsAsync(userId, historyCutoff, ct);
            pulled += p6.Pulled; pushed += p6.Pushed;

            var customSynced = await _cloudCatalog.SyncCustomFoodsAsync(_foodRepo, ct);
            pushed += customSynced;

            LastSyncedAtUtc = DateTime.UtcNow;
            await _storage.SetAsync(LastSyncKey, LastSyncedAtUtc.Value.ToString("O", CultureInfo.InvariantCulture), ct);
            await _storage.SetAsync(LastSyncUserKey, userId.ToString(), ct);

            var scopeNote = historyCutoff.HasValue ? " (last 14 days)" : " (full history)";
            var summary = pulled == 0 && pushed == 0
                ? $"Up to date{scopeNote}."
                : $"Synced{scopeNote}: {pulled} pulled, {pushed} pushed.";
            LastSyncSummary = summary;
            return new SyncResult(true, pulled, pushed, summary);
        }
        catch (HttpRequestException)
        {
            LastSyncSummary = "Offline — using local data.";
            return new SyncResult(false, 0, 0, LastSyncSummary);
        }
        catch (TaskCanceledException)
        {
            return new SyncResult(false, 0, 0, "Sync timed out.");
        }
        catch (Exception ex)
        {
            if (_errorLog is not null)
                await _errorLog.LogErrorAsync("PersonalSync", ex.Message, ex.ToString(), CancellationToken.None);
            LastSyncSummary = "Sync hit an unexpected error. You can try again or report a problem in Settings.";
            return new SyncResult(false, 0, 0, LastSyncSummary);
        }
        finally
        {
            IsSyncing = false;
            NotifyChanged();
            _syncLock.Release();
        }
    }

    private async Task<(int Pulled, int Pushed)> SyncProfileAsync(Guid userId, CancellationToken ct)
    {
        var local = await _profileRepo.GetOrCreateAsync(ct);
        var url = $"{_options.BaseUrl}/rest/v1/user_profiles?select=*&user_id=eq.{userId}&limit=1";
        using var req = CreateRequest(HttpMethod.Get, url);
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();

        var body = await resp.Content.ReadAsStringAsync(ct);
        var remote = ParseProfile(body, local.Id);

        if (remote is not null && remote.UpdatedAtUtc > local.UpdatedAtUtc.AddSeconds(1))
        {
            await _profileRepo.SaveFromSyncAsync(remote, ct);
            return (1, 0);
        }

        if (remote is null || local.UpdatedAtUtc > remote.UpdatedAtUtc.AddSeconds(1))
        {
            var json = SerializeProfile(userId, local);
            await UpsertAsync("user_profiles", "user_id", json, ct);
            return (0, 1);
        }

        return (0, 0);
    }

    private async Task<(int Pulled, int Pushed)> SyncMealSlotsAsync(Guid userId, CancellationToken ct)
    {
        var localItems = await _slotRepo.GetAllAsync(includeArchived: true, ct);
        var localById = localItems.ToDictionary(s => s.Id);

        var url = $"{_options.BaseUrl}/rest/v1/meal_slots?select=*&user_id=eq.{userId}";
        using var req = CreateRequest(HttpMethod.Get, url);
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();

        var remoteItems = ParseMealSlots(await resp.Content.ReadAsStringAsync(ct));
        var remoteById = remoteItems.ToDictionary(s => s.Id);

        var pulled = 0;
        foreach (var remote in remoteItems)
        {
            if (!localById.TryGetValue(remote.Id, out var local) || remote.UpdatedAtUtc > local.UpdatedAtUtc.AddSeconds(1))
            {
                await _slotRepo.SaveFromSyncAsync(remote, ct);
                pulled++;
            }
        }

        var toPush = localItems
            .Where(l => !remoteById.TryGetValue(l.Id, out var r) || l.UpdatedAtUtc > r.UpdatedAtUtc.AddSeconds(1))
            .ToList();

        if (toPush.Count > 0)
        {
            await UpsertAsync("meal_slots", "user_id,id", SerializeMealSlots(userId, toPush), ct);
        }

        return (pulled, toPush.Count);
    }

    private async Task<(int Pulled, int Pushed)> SyncMealsAsync(Guid userId, CancellationToken ct)
    {
        var localItems = await _mealRepo.GetAllForSyncAsync(ct);
        var localById = localItems.ToDictionary(m => m.Id);

        var url = $"{_options.BaseUrl}/rest/v1/meals?select=*&user_id=eq.{userId}";
        using var req = CreateRequest(HttpMethod.Get, url);
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();

        var remoteItems = ParseMeals(await resp.Content.ReadAsStringAsync(ct));
        var remoteById = remoteItems.ToDictionary(m => m.Id);

        var pulled = 0;
        foreach (var remote in remoteItems)
        {
            if (!localById.TryGetValue(remote.Id, out var local) || remote.UpdatedAtUtc > local.UpdatedAtUtc.AddSeconds(1))
            {
                await _mealRepo.SaveFromSyncAsync(remote, ct);
                pulled++;
            }
        }

        var toPush = localItems
            .Where(l => !remoteById.TryGetValue(l.Id, out var r) || l.UpdatedAtUtc > r.UpdatedAtUtc.AddSeconds(1))
            .ToList();

        if (toPush.Count > 0)
        {
            await UpsertAsync("meals", "user_id,id", SerializeMeals(userId, toPush), ct);
        }

        return (pulled, toPush.Count);
    }

    private async Task<(int Pulled, int Pushed)> SyncFoodLogsAsync(Guid userId, DateOnly? cutoffDate, CancellationToken ct)
    {
        var localItems = await _logRepo.GetAllForSyncAsync(cutoffDate, ct);
        var localById = localItems.ToDictionary(e => e.Id);

        var url = cutoffDate.HasValue
            ? $"{_options.BaseUrl}/rest/v1/food_log_entries?select=*&user_id=eq.{userId}&date=gte.{cutoffDate.Value:yyyy-MM-dd}"
            : $"{_options.BaseUrl}/rest/v1/food_log_entries?select=*&user_id=eq.{userId}";
        using var req = CreateRequest(HttpMethod.Get, url);
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();

        var remoteItems = ParseFoodLogs(await resp.Content.ReadAsStringAsync(ct));
        var remoteById = remoteItems.ToDictionary(e => e.Id);

        var pulled = 0;
        foreach (var remote in remoteItems)
        {
            if (!localById.TryGetValue(remote.Id, out var local) || remote.UpdatedAtUtc > local.UpdatedAtUtc.AddSeconds(1))
            {
                await _logRepo.SaveFromSyncAsync(remote, ct);
                pulled++;
            }
        }

        var toPush = localItems
            .Where(l => !remoteById.TryGetValue(l.Id, out var r) || l.UpdatedAtUtc > r.UpdatedAtUtc.AddSeconds(1))
            .ToList();

        if (toPush.Count > 0)
        {
            await UpsertAsync("food_log_entries", "user_id,id", SerializeFoodLogs(userId, toPush), ct);
        }

        return (pulled, toPush.Count);
    }

    private async Task<(int Pulled, int Pushed)> SyncBodyMeasurementsAsync(Guid userId, DateOnly? cutoffDate, CancellationToken ct)
    {
        var localItems = await _bodyRepo.GetAllForSyncAsync(cutoffDate, ct);
        var localById = localItems.ToDictionary(m => m.Id);

        var url = cutoffDate.HasValue
            ? $"{_options.BaseUrl}/rest/v1/body_measurements?select=*&user_id=eq.{userId}&date=gte.{cutoffDate.Value:yyyy-MM-dd}"
            : $"{_options.BaseUrl}/rest/v1/body_measurements?select=*&user_id=eq.{userId}";
        using var req = CreateRequest(HttpMethod.Get, url);
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();

        var remoteItems = ParseBodyMeasurements(await resp.Content.ReadAsStringAsync(ct));
        var remoteById = remoteItems.ToDictionary(m => m.Id);

        var pulled = 0;
        foreach (var remote in remoteItems)
        {
            if (!localById.TryGetValue(remote.Id, out var local) || remote.UpdatedAtUtc > local.UpdatedAtUtc.AddSeconds(1))
            {
                await _bodyRepo.SaveFromSyncAsync(remote, ct);
                pulled++;
            }
        }

        var toPush = localItems
            .Where(l => !remoteById.TryGetValue(l.Id, out var r) || l.UpdatedAtUtc > r.UpdatedAtUtc.AddSeconds(1))
            .ToList();

        if (toPush.Count > 0)
        {
            await UpsertAsync("body_measurements", "user_id,id", SerializeBodyMeasurements(userId, toPush), ct);
        }

        return (pulled, toPush.Count);
    }

    private async Task<(int Pulled, int Pushed)> SyncWaterLogsAsync(Guid userId, DateOnly? cutoffDate, CancellationToken ct)
    {
        var localItems = await _waterRepo.GetAllForSyncAsync(cutoffDate, ct);
        var localByDate = localItems.ToDictionary(w => w.Date);

        var url = cutoffDate.HasValue
            ? $"{_options.BaseUrl}/rest/v1/water_logs?select=*&user_id=eq.{userId}&date=gte.{cutoffDate.Value:yyyy-MM-dd}"
            : $"{_options.BaseUrl}/rest/v1/water_logs?select=*&user_id=eq.{userId}";
        using var req = CreateRequest(HttpMethod.Get, url);
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();

        var remoteItems = ParseWaterLogs(await resp.Content.ReadAsStringAsync(ct));
        var remoteByDate = remoteItems.ToDictionary(w => w.Date);

        var pulled = 0;
        foreach (var remote in remoteItems)
        {
            if (!localByDate.TryGetValue(remote.Date, out var local) || remote.UpdatedAtUtc > local.UpdatedAtUtc.AddSeconds(1))
            {
                await _waterRepo.SaveFromSyncAsync(remote, ct);
                pulled++;
            }
        }

        var toPush = localItems
            .Where(l => !remoteByDate.TryGetValue(l.Date, out var r) || l.UpdatedAtUtc > r.UpdatedAtUtc.AddSeconds(1))
            .ToList();

        if (toPush.Count > 0)
        {
            await UpsertAsync("water_logs", "user_id,date", SerializeWaterLogs(userId, toPush), ct);
        }

        return (pulled, toPush.Count);
    }

    private async Task UpsertAsync(string table, string onConflict, string jsonBody, CancellationToken ct)
    {
        var url = $"{_options.BaseUrl}/rest/v1/{table}?on_conflict={onConflict}";
        using var req = CreateRequest(HttpMethod.Post, url, jsonBody, prefer: "resolution=merge-duplicates,return=minimal");
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string url, string? jsonBody = null, string? prefer = null)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add("apikey", _options.PublishableKey);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (_auth.CurrentSession is { AccessToken.Length: > 0 } session)
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);

        if (!string.IsNullOrWhiteSpace(prefer))
            req.Headers.Add("Prefer", prefer);

        if (jsonBody is not null)
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

        return req;
    }

    private void NotifyChanged() => SyncStateChanged?.Invoke();

    public void Dispose()
    {
        _debounceCts?.Cancel();
        _debounceCts?.Dispose();
        _syncLock.Dispose();
    }

    // --- Serialization helpers (100% trim-safe via Utf8JsonWriter) ---

    private static string SerializeProfile(Guid userId, UserProfile p)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartArray();
            w.WriteStartObject();
            w.WriteString("user_id", userId.ToString());
            w.WriteNumber("daily_calorie_goal", p.DailyCalorieGoal);
            w.WriteNumber("protein_goal_g", p.ProteinGoalG);
            w.WriteNumber("carbs_goal_g", p.CarbsGoalG);
            w.WriteNumber("fat_goal_g", p.FatGoalG);
            w.WriteNumber("saturated_fat_goal_g", p.SaturatedFatGoalG);
            w.WriteNumber("sugar_goal_g", p.SugarGoalG);
            w.WriteNumber("salt_goal_g", p.SaltGoalG);
            w.WriteNumber("fibre_goal_g", p.FibreGoalG);
            WriteNullableDouble(w, "height_cm", p.HeightCm);
            WriteNullableInt(w, "age_years", p.AgeYears);
            w.WriteNumber("biological_sex", (int)p.BiologicalSex);
            w.WriteNumber("activity_level", (int)p.ActivityLevel);
            WriteNullableDouble(w, "goal_weight_kg", p.GoalWeightKg);
            w.WriteNumber("weekly_weight_change_kg", p.WeeklyWeightChangeKg);
            w.WriteNumber("daily_water_goal_ml", p.DailyWaterGoalMl);
            w.WriteNumber("theme_mode", (int)p.ThemeMode);
            w.WriteNumber("color_scheme", (int)p.ColorScheme);
            w.WriteNumber("unit_system", (int)p.UnitSystem);
            w.WriteBoolean("pin_calorie_summary", p.PinCalorieSummary);
            w.WriteNumber("summary_style", (int)p.SummaryStyle);
            w.WriteBoolean("show_foods_in_bottom_nav", p.ShowFoodsInBottomNav);
            w.WriteNumber("settings_button_placement", (int)p.SettingsButtonPlacement);
            w.WriteNumber("calendar_button_placement", (int)p.CalendarButtonPlacement);
            w.WriteNumber("page_title_alignment", (int)p.PageTitleAlignment);
            w.WriteNumber("bottom_nav_icon_size", (int)p.BottomNavIconSize);
            w.WriteNumber("text_scale", (int)p.TextScale);
            w.WriteBoolean("high_contrast", p.HighContrast);
            w.WriteBoolean("reduce_motion", p.ReduceMotion);
            w.WriteNumber("seasonal_theme_mode", (int)p.SeasonalThemeMode);
            w.WriteNumber("manual_seasonal_theme", (int)p.ManualSeasonalTheme);
            w.WriteNumber("diary_quick_add_style", (int)p.DiaryQuickAddStyle);
            w.WriteBoolean("show_food_images", p.ShowFoodImages);
            w.WriteString("updated_at_utc", FormatUtc(p.UpdatedAtUtc));
            w.WriteEndObject();
            w.WriteEndArray();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string SerializeMealSlots(Guid userId, IReadOnlyList<MealSlot> items)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartArray();
            foreach (var s in items)
            {
                w.WriteStartObject();
                w.WriteString("user_id", userId.ToString());
                w.WriteString("id", s.Id.ToString());
                w.WriteString("name", s.Name);
                w.WriteString("icon", s.Icon);
                w.WriteNumber("sort_order", s.SortOrder);
                w.WriteBoolean("is_archived", s.IsArchived);
                w.WriteString("updated_at_utc", FormatUtc(s.UpdatedAtUtc));
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string SerializeMeals(Guid userId, IReadOnlyList<Meal> items)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartArray();
            foreach (var m in items)
            {
                w.WriteStartObject();
                w.WriteString("user_id", userId.ToString());
                w.WriteString("id", m.Id.ToString());
                w.WriteString("name", m.Name);
                WriteNullableString(w, "notes", m.Notes);
                w.WriteNumber("default_servings", m.DefaultServings);
                w.WritePropertyName("ingredients_json");
                w.WriteStartArray();
                foreach (var ing in m.Ingredients)
                {
                    w.WriteStartObject();
                    w.WriteString("id", ing.Id.ToString());
                    w.WriteString("food_item_id", ing.FoodItemId.ToString());
                    w.WriteString("food_name_snapshot", ing.FoodNameSnapshot);
                    w.WriteNumber("quantity_grams", ing.QuantityGrams);
                    w.WriteNumber("calories_kcal", ing.CaloriesKcal);
                    w.WriteNumber("fat_g", ing.FatG);
                    w.WriteNumber("saturated_fat_g", ing.SaturatedFatG);
                    w.WriteNumber("carbs_g", ing.CarbsG);
                    w.WriteNumber("sugars_g", ing.SugarsG);
                    w.WriteNumber("fibre_g", ing.FibreG);
                    w.WriteNumber("protein_g", ing.ProteinG);
                    w.WriteNumber("salt_g", ing.SaltG);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteBoolean("is_deleted", m.IsDeleted);
                w.WriteString("updated_at_utc", FormatUtc(m.UpdatedAtUtc));
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string SerializeFoodLogs(Guid userId, IReadOnlyList<FoodLogEntry> items)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartArray();
            foreach (var e in items)
            {
                w.WriteStartObject();
                w.WriteString("user_id", userId.ToString());
                w.WriteString("id", e.Id.ToString());
                w.WriteString("date", e.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                w.WriteString("meal_slot_id", e.MealSlotId.ToString());
                WriteNullableGuid(w, "food_item_id", e.FoodItemId);
                WriteNullableGuid(w, "meal_id", e.MealId);
                w.WriteString("name_snapshot", e.NameSnapshot);
                WriteNullableString(w, "brand_snapshot", e.BrandSnapshot);
                w.WriteNumber("quantity_grams", e.QuantityGrams);
                w.WriteNumber("servings", e.Servings);
                w.WriteString("serving_label", e.ServingLabel);
                w.WriteString("measurement_unit", e.UnitLabel);
                w.WriteNumber("calories_kcal", e.CaloriesKcal);
                w.WriteNumber("fat_g", e.FatG);
                w.WriteNumber("saturated_fat_g", e.SaturatedFatG);
                w.WriteNumber("carbs_g", e.CarbsG);
                w.WriteNumber("sugars_g", e.SugarsG);
                w.WriteNumber("fibre_g", e.FibreG);
                w.WriteNumber("protein_g", e.ProteinG);
                w.WriteNumber("salt_g", e.SaltG);
                w.WriteBoolean("is_deleted", e.IsDeleted);
                w.WriteString("logged_at_utc", FormatUtc(e.LoggedAtUtc));
                w.WriteString("updated_at_utc", FormatUtc(e.UpdatedAtUtc));
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string SerializeBodyMeasurements(Guid userId, IReadOnlyList<BodyMeasurement> items)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartArray();
            foreach (var m in items)
            {
                w.WriteStartObject();
                w.WriteString("user_id", userId.ToString());
                w.WriteString("id", m.Id.ToString());
                w.WriteString("date", m.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                WriteNullableDouble(w, "weight_kg", m.WeightKg);
                WriteNullableDouble(w, "height_cm", m.HeightCm);
                WriteNullableDouble(w, "neck_cm", m.NeckCm);
                WriteNullableDouble(w, "waist_cm", m.WaistCm);
                WriteNullableDouble(w, "hip_cm", m.HipCm);
                WriteNullableDouble(w, "manual_body_fat_percent", m.ManualBodyFatPercent);
                WriteNullableDouble(w, "computed_bmi", m.ComputedBmi);
                WriteNullableDouble(w, "computed_body_fat_percent", m.ComputedBodyFatPercent);
                WriteNullableString(w, "notes", m.Notes);
                w.WriteBoolean("is_deleted", m.IsDeleted);
                w.WriteString("updated_at_utc", FormatUtc(m.UpdatedAtUtc));
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string SerializeWaterLogs(Guid userId, IReadOnlyList<WaterLog> items)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartArray();
            foreach (var log in items)
            {
                w.WriteStartObject();
                w.WriteString("user_id", userId.ToString());
                w.WriteString("date", log.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                w.WriteNumber("amount_ml", log.AmountMl);
                w.WriteString("updated_at_utc", FormatUtc(log.UpdatedAtUtc));
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    // --- Parsing helpers ---

    private static UserProfile? ParseProfile(string json, Guid localId)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            return null;
        var r = doc.RootElement[0];
        return new UserProfile
        {
            Id = localId,
            DailyCalorieGoal = GetDouble(r, "daily_calorie_goal", 2000),
            ProteinGoalG = GetDouble(r, "protein_goal_g", 120),
            CarbsGoalG = GetDouble(r, "carbs_goal_g", 225),
            FatGoalG = GetDouble(r, "fat_goal_g", 65),
            SaturatedFatGoalG = GetDouble(r, "saturated_fat_goal_g", 20),
            SugarGoalG = GetDouble(r, "sugar_goal_g", 45),
            SaltGoalG = GetDouble(r, "salt_goal_g", 6),
            FibreGoalG = GetDouble(r, "fibre_goal_g", 30),
            HeightCm = GetNullableDouble(r, "height_cm"),
            AgeYears = GetNullableInt(r, "age_years") ?? 30,
            BiologicalSex = (BiologicalSex)GetInt(r, "biological_sex"),
            ActivityLevel = (ActivityLevel)GetInt(r, "activity_level", (int)ActivityLevel.Moderate),
            GoalWeightKg = GetNullableDouble(r, "goal_weight_kg"),
            WeeklyWeightChangeKg = GetDouble(r, "weekly_weight_change_kg", -0.5),
            DailyWaterGoalMl = GetInt(r, "daily_water_goal_ml", 2000),
            ThemeMode = (ThemeMode)GetInt(r, "theme_mode"),
            ColorScheme = (ColorScheme)GetInt(r, "color_scheme"),
            UnitSystem = (UnitSystem)GetInt(r, "unit_system"),
            PinCalorieSummary = GetBool(r, "pin_calorie_summary", true),
            SummaryStyle = (CalorieSummaryStyle)GetInt(r, "summary_style"),
            ShowFoodsInBottomNav = GetBool(r, "show_foods_in_bottom_nav", true),
            SettingsButtonPlacement = (NavButtonPlacement)GetInt(r, "settings_button_placement", (int)NavButtonPlacement.TopLeft),
            CalendarButtonPlacement = (NavButtonPlacement)GetInt(r, "calendar_button_placement", (int)NavButtonPlacement.TopRight),
            PageTitleAlignment = (PageTitleAlignment)GetInt(r, "page_title_alignment", (int)PageTitleAlignment.Left),
            BottomNavIconSize = (BottomNavIconSize)GetInt(r, "bottom_nav_icon_size", (int)BottomNavIconSize.Default),
            TextScale = (TextScale)GetInt(r, "text_scale", (int)TextScale.Default),
            HighContrast = GetBool(r, "high_contrast", false),
            ReduceMotion = GetBool(r, "reduce_motion", false),
            SeasonalThemeMode = (SeasonalThemeMode)GetInt(r, "seasonal_theme_mode", (int)SeasonalThemeMode.Off),
            ManualSeasonalTheme = (SeasonalTheme)GetInt(r, "manual_seasonal_theme", (int)SeasonalTheme.Christmas),
            DiaryQuickAddStyle = (DiaryQuickAddStyle)GetInt(r, "diary_quick_add_style", (int)DiaryQuickAddStyle.FloatingButton),
            ShowFoodImages = GetBool(r, "show_food_images", false),
            UpdatedAtUtc = GetDateTimeUtc(r, "updated_at_utc")
        };
    }

    private static List<MealSlot> ParseMealSlots(string json)
    {
        var list = new List<MealSlot>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
        foreach (var r in doc.RootElement.EnumerateArray())
        {
            var id = GetGuid(r, "id");
            if (id == Guid.Empty) continue;
            list.Add(new MealSlot
            {
                Id = id,
                Name = GetString(r, "name"),
                Icon = GetString(r, "icon", "foods"),
                SortOrder = GetInt(r, "sort_order"),
                IsArchived = GetBool(r, "is_archived"),
                UpdatedAtUtc = GetDateTimeUtc(r, "updated_at_utc")
            });
        }
        return list;
    }

    private static List<Meal> ParseMeals(string json)
    {
        var list = new List<Meal>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
        foreach (var r in doc.RootElement.EnumerateArray())
        {
            var id = GetGuid(r, "id");
            if (id == Guid.Empty) continue;
            var meal = new Meal
            {
                Id = id,
                Name = GetString(r, "name"),
                Notes = GetNullableString(r, "notes"),
                DefaultServings = GetDouble(r, "default_servings", 1),
                IsDeleted = GetBool(r, "is_deleted"),
                UpdatedAtUtc = GetDateTimeUtc(r, "updated_at_utc")
            };

            if (r.TryGetProperty("ingredients_json", out var ingArr) && ingArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var ing in ingArr.EnumerateArray())
                {
                    meal.Ingredients.Add(new MealIngredient
                    {
                        Id = GetGuid(ing, "id") is var iid && iid != Guid.Empty ? iid : Guid.NewGuid(),
                        MealId = id,
                        FoodItemId = GetGuid(ing, "food_item_id"),
                        FoodNameSnapshot = GetString(ing, "food_name_snapshot"),
                        QuantityGrams = GetDouble(ing, "quantity_grams"),
                        CaloriesKcal = GetDouble(ing, "calories_kcal"),
                        FatG = GetDouble(ing, "fat_g"),
                        SaturatedFatG = GetDouble(ing, "saturated_fat_g"),
                        CarbsG = GetDouble(ing, "carbs_g"),
                        SugarsG = GetDouble(ing, "sugars_g"),
                        FibreG = GetDouble(ing, "fibre_g"),
                        ProteinG = GetDouble(ing, "protein_g"),
                        SaltG = GetDouble(ing, "salt_g")
                    });
                }
            }
            list.Add(meal);
        }
        return list;
    }

    private static List<FoodLogEntry> ParseFoodLogs(string json)
    {
        var list = new List<FoodLogEntry>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
        foreach (var r in doc.RootElement.EnumerateArray())
        {
            var id = GetGuid(r, "id");
            if (id == Guid.Empty) continue;
            list.Add(new FoodLogEntry
            {
                Id = id,
                Date = GetDateOnly(r, "date"),
                MealSlotId = GetGuid(r, "meal_slot_id"),
                FoodItemId = GetNullableGuid(r, "food_item_id"),
                MealId = GetNullableGuid(r, "meal_id"),
                NameSnapshot = GetString(r, "name_snapshot"),
                BrandSnapshot = GetNullableString(r, "brand_snapshot"),
                QuantityGrams = GetDouble(r, "quantity_grams"),
                Servings = GetDouble(r, "servings", 1),
                ServingLabel = GetString(r, "serving_label", "100g"),
                MeasurementUnit = FoodItem.NormalizeUnit(GetString(r, "measurement_unit", "g")),
                CaloriesKcal = GetDouble(r, "calories_kcal"),
                FatG = GetDouble(r, "fat_g"),
                SaturatedFatG = GetDouble(r, "saturated_fat_g"),
                CarbsG = GetDouble(r, "carbs_g"),
                SugarsG = GetDouble(r, "sugars_g"),
                FibreG = GetDouble(r, "fibre_g"),
                ProteinG = GetDouble(r, "protein_g"),
                SaltG = GetDouble(r, "salt_g"),
                IsDeleted = GetBool(r, "is_deleted"),
                LoggedAtUtc = GetDateTimeUtc(r, "logged_at_utc"),
                UpdatedAtUtc = GetDateTimeUtc(r, "updated_at_utc")
            });
        }
        return list;
    }

    private static List<BodyMeasurement> ParseBodyMeasurements(string json)
    {
        var list = new List<BodyMeasurement>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
        foreach (var r in doc.RootElement.EnumerateArray())
        {
            var id = GetGuid(r, "id");
            if (id == Guid.Empty) continue;
            list.Add(new BodyMeasurement
            {
                Id = id,
                Date = GetDateOnly(r, "date"),
                WeightKg = GetNullableDouble(r, "weight_kg"),
                HeightCm = GetNullableDouble(r, "height_cm"),
                NeckCm = GetNullableDouble(r, "neck_cm"),
                WaistCm = GetNullableDouble(r, "waist_cm"),
                HipCm = GetNullableDouble(r, "hip_cm"),
                ManualBodyFatPercent = GetNullableDouble(r, "manual_body_fat_percent"),
                ComputedBmi = GetNullableDouble(r, "computed_bmi"),
                ComputedBodyFatPercent = GetNullableDouble(r, "computed_body_fat_percent"),
                Notes = GetNullableString(r, "notes"),
                IsDeleted = GetBool(r, "is_deleted"),
                UpdatedAtUtc = GetDateTimeUtc(r, "updated_at_utc")
            });
        }
        return list;
    }

    private static List<WaterLog> ParseWaterLogs(string json)
    {
        var list = new List<WaterLog>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
        foreach (var r in doc.RootElement.EnumerateArray())
        {
            list.Add(new WaterLog
            {
                Date = GetDateOnly(r, "date"),
                AmountMl = GetInt(r, "amount_ml"),
                UpdatedAtUtc = GetDateTimeUtc(r, "updated_at_utc")
            });
        }
        return list;
    }

    private static string FormatUtc(DateTime dt) =>
        (dt == default ? DateTime.UtcNow : dt.ToUniversalTime()).ToString("O", CultureInfo.InvariantCulture);

    private static void WriteNullableString(Utf8JsonWriter w, string name, string? val)
    {
        if (string.IsNullOrWhiteSpace(val)) w.WriteNull(name);
        else w.WriteString(name, val);
    }

    private static void WriteNullableGuid(Utf8JsonWriter w, string name, Guid? val)
    {
        if (val.HasValue) w.WriteString(name, val.Value.ToString());
        else w.WriteNull(name);
    }

    private static void WriteNullableDouble(Utf8JsonWriter w, string name, double? val)
    {
        if (val.HasValue) w.WriteNumber(name, val.Value);
        else w.WriteNull(name);
    }

    private static void WriteNullableInt(Utf8JsonWriter w, string name, int? val)
    {
        if (val.HasValue) w.WriteNumber(name, val.Value);
        else w.WriteNull(name);
    }

    private static Guid GetGuid(JsonElement r, string prop) =>
        r.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String && Guid.TryParse(el.GetString(), out var g) ? g : Guid.Empty;

    private static Guid? GetNullableGuid(JsonElement r, string prop) =>
        r.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String && Guid.TryParse(el.GetString(), out var g) ? g : null;

    private static string GetString(JsonElement r, string prop, string fallback = "") =>
        r.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() ?? fallback : fallback;

    private static string? GetNullableString(JsonElement r, string prop) =>
        r.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(el.GetString()) ? el.GetString() : null;

    private static int GetInt(JsonElement r, string prop, int fallback = 0) =>
        r.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var v) ? v : fallback;

    private static int? GetNullableInt(JsonElement r, string prop) =>
        r.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var v) ? v : null;

    private static double GetDouble(JsonElement r, string prop, double fallback = 0) =>
        r.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var v) ? v : fallback;

    private static double? GetNullableDouble(JsonElement r, string prop) =>
        r.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var v) ? v : null;

    private static bool GetBool(JsonElement r, string prop, bool fallback = false) =>
        r.TryGetProperty(prop, out var el) && (el.ValueKind == JsonValueKind.True || el.ValueKind == JsonValueKind.False)
            ? el.GetBoolean()
            : fallback;

    private static DateOnly GetDateOnly(JsonElement r, string prop) =>
        r.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String && DateOnly.TryParse(el.GetString(), CultureInfo.InvariantCulture, out var d)
            ? d
            : DateOnly.FromDateTime(DateTime.UtcNow);

    private static DateTime GetDateTimeUtc(JsonElement r, string prop) =>
        r.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(el.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
            ? dto.UtcDateTime
            : DateTime.UtcNow;
}
