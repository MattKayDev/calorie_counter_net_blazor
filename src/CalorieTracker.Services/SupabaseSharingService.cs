using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CalorieTracker.Domain.Enums;
using CalorieTracker.Domain.Models;

namespace CalorieTracker.Services;

public interface IClipboardService
{
    Task<bool> CopyTextAsync(string text, CancellationToken ct = default);
}

public sealed record ShareCreateResult(bool Succeeded, string? ShareCode, string Message);

public sealed record SharedItemPreview(
    string ShareCode,
    string ItemType,
    string Title,
    FoodItem? Food,
    Meal? Meal);

public sealed record DiaryShareRecord(
    Guid Id,
    Guid OwnerUserId,
    Guid? ViewerUserId,
    string InviteCode,
    string OwnerLabel,
    bool ShareBodyMetrics,
    string Status,
    DateTime CreatedAtUtc);

public sealed record DiaryShareResult(bool Succeeded, DiaryShareRecord? Share, string Message);

public sealed record SharedDiarySnapshot(
    UserProfile Profile,
    List<MealSlot> Slots,
    List<FoodLogEntry> Entries,
    WaterLog WaterLog,
    BodyMeasurement? LatestBodyMeasurement);

public interface ISupabaseSharingService
{
    Task<ShareCreateResult> ShareFoodAsync(FoodItem food, CancellationToken ct = default);
    Task<ShareCreateResult> ShareMealAsync(Meal meal, CancellationToken ct = default);
    Task<SharedItemPreview?> LookupSharedItemAsync(string shareCode, CancellationToken ct = default);

    Task<DiaryShareResult> CreateDiaryInviteAsync(string ownerLabel, bool shareBodyMetrics, CancellationToken ct = default);
    Task<DiaryShareResult> AcceptDiaryInviteAsync(string inviteCode, CancellationToken ct = default);
    Task<List<DiaryShareRecord>> GetMyOutgoingSharesAsync(CancellationToken ct = default);
    Task<List<DiaryShareRecord>> GetDiariesSharedWithMeAsync(CancellationToken ct = default);
    Task<bool> RevokeDiaryShareAsync(Guid shareId, CancellationToken ct = default);
    Task<SharedDiarySnapshot?> LoadSharedDiaryDayAsync(Guid ownerUserId, DateOnly date, bool includeBodyMetrics, CancellationToken ct = default);
}

public sealed class SupabaseSharingService : ISupabaseSharingService
{
    private const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    private readonly HttpClient _http;
    private readonly SupabaseOptions _options;
    private readonly IAuthService _auth;
    private readonly IErrorLogService? _errorLog;

    public SupabaseSharingService(
        HttpClient http,
        SupabaseOptions options,
        IAuthService auth,
        IErrorLogService? errorLog = null)
    {
        _http = http;
        _options = options;
        _auth = auth;
        _errorLog = errorLog;
    }

    public async Task<ShareCreateResult> ShareFoodAsync(FoodItem food, CancellationToken ct = default)
    {
        if (!_options.IsConfigured)
            return new ShareCreateResult(false, null, "Cloud sharing is not configured.");
        if (!_auth.IsAuthenticated || _auth.CurrentSession is null)
            return new ShareCreateResult(false, null, "Sign in to share custom foods.");

        var code = GenerateShareCode("FOOD");
        var payloadJson = SerializeFoodPayload(food);
        return await InsertSharedItemAsync(code, _auth.CurrentSession.UserId, "food", food.Name.Trim(), payloadJson, ct);
    }

    public async Task<ShareCreateResult> ShareMealAsync(Meal meal, CancellationToken ct = default)
    {
        if (!_options.IsConfigured)
            return new ShareCreateResult(false, null, "Cloud sharing is not configured.");
        if (!_auth.IsAuthenticated || _auth.CurrentSession is null)
            return new ShareCreateResult(false, null, "Sign in to share saved meals.");

        var code = GenerateShareCode("MEAL");
        var payloadJson = SerializeMealPayload(meal);
        return await InsertSharedItemAsync(code, _auth.CurrentSession.UserId, "meal", meal.Name.Trim(), payloadJson, ct);
    }

    public async Task<SharedItemPreview?> LookupSharedItemAsync(string shareCode, CancellationToken ct = default)
    {
        if (!_options.IsConfigured) return null;
        var clean = shareCode.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(clean)) return null;

        try
        {
            var url = $"{_options.BaseUrl}/rest/v1/shared_items?select=share_code,item_type,title,payload_json&share_code=eq.{Uri.EscapeDataString(clean)}&limit=1";
            using var req = CreateRequest(HttpMethod.Get, url);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
                return null;

            var row = doc.RootElement[0];
            var code = GetString(row, "share_code", clean);
            var itemType = GetString(row, "item_type");
            var title = GetString(row, "title");
            if (!row.TryGetProperty("payload_json", out var payloadEl) || payloadEl.ValueKind != JsonValueKind.Object)
                return null;

            if (string.Equals(itemType, "food", StringComparison.OrdinalIgnoreCase))
            {
                var food = ParseFoodPayload(payloadEl);
                return new SharedItemPreview(code, "food", title, food, null);
            }

            if (string.Equals(itemType, "meal", StringComparison.OrdinalIgnoreCase))
            {
                var meal = ParseMealPayload(payloadEl);
                return new SharedItemPreview(code, "meal", title, null, meal);
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    public async Task<DiaryShareResult> CreateDiaryInviteAsync(string ownerLabel, bool shareBodyMetrics, CancellationToken ct = default)
    {
        if (!_options.IsConfigured)
            return new DiaryShareResult(false, null, "Cloud sharing is not configured.");
        if (!_auth.IsAuthenticated || _auth.CurrentSession is null)
            return new DiaryShareResult(false, null, "Sign in to share your diary.");

        var cleanLabel = string.IsNullOrWhiteSpace(ownerLabel) ? _auth.CurrentSession.Email.Split('@')[0] : ownerLabel.Trim();
        var code = GenerateShareCode("DIARY");
        var id = Guid.NewGuid();
        var now = DateTime.UtcNow;

        try
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteString("id", id.ToString());
                w.WriteString("owner_user_id", _auth.CurrentSession.UserId.ToString());
                w.WriteString("invite_code", code);
                w.WriteString("owner_label", cleanLabel);
                w.WriteBoolean("share_body_metrics", shareBodyMetrics);
                w.WriteString("status", "pending");
                w.WriteString("created_at_utc", now.ToString("O", CultureInfo.InvariantCulture));
                w.WriteString("updated_at_utc", now.ToString("O", CultureInfo.InvariantCulture));
                w.WriteEndObject();
            }

            var url = $"{_options.BaseUrl}/rest/v1/diary_shares";
            using var req = CreateRequest(HttpMethod.Post, url, Encoding.UTF8.GetString(ms.ToArray()), prefer: "return=minimal");
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var errBody = await resp.Content.ReadAsStringAsync(ct);
                if (_errorLog is not null)
                    await _errorLog.LogErrorAsync("Sharing.CreateInvite", $"Failed to create diary invite (HTTP {(int)resp.StatusCode})", errBody, CancellationToken.None);
                return new DiaryShareResult(false, null, "Could not create invite code right now. Please try again.");
            }

            var record = new DiaryShareRecord(id, _auth.CurrentSession.UserId, null, code, cleanLabel, shareBodyMetrics, "pending", now);
            return new DiaryShareResult(true, record, $"Invite code {code} created.");
        }
        catch
        {
            return new DiaryShareResult(false, null, "Offline or network error while creating invite.");
        }
    }

    public async Task<DiaryShareResult> AcceptDiaryInviteAsync(string inviteCode, CancellationToken ct = default)
    {
        if (!_options.IsConfigured)
            return new DiaryShareResult(false, null, "Cloud sharing is not configured.");
        if (!_auth.IsAuthenticated || _auth.CurrentSession is null)
            return new DiaryShareResult(false, null, "Sign in to accept a shared diary invite.");

        var clean = inviteCode.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(clean))
            return new DiaryShareResult(false, null, "Enter an invite code.");

        try
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteString("p_invite_code", clean);
                w.WriteEndObject();
            }

            var url = $"{_options.BaseUrl}/rest/v1/rpc/accept_diary_share";
            using var req = CreateRequest(HttpMethod.Post, url, Encoding.UTF8.GetString(ms.ToArray()));
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);

            if (!resp.IsSuccessStatusCode)
            {
                var rawErr = ExtractPostgrestError(body, "Invite code not found or already used.");
                var friendly = SupabaseErrorLogService.SanitizeUserError(rawErr, "Could not accept this invite code right now. Please try again.");
                if (_errorLog is not null)
                    await _errorLog.LogErrorAsync("Sharing.AcceptInvite", rawErr, $"HTTP {(int)resp.StatusCode}: {body}", CancellationToken.None);
                return new DiaryShareResult(false, null, friendly);
            }

            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
            {
                var r = doc.RootElement[0];
                var share = new DiaryShareRecord(
                    GetGuid(r, "id"),
                    GetGuid(r, "owner_user_id"),
                    _auth.CurrentSession.UserId,
                    clean,
                    GetString(r, "owner_label", "Shared Diary"),
                    GetBool(r, "share_body_metrics"),
                    GetString(r, "status", "accepted"),
                    DateTime.UtcNow);
                return new DiaryShareResult(true, share, $"Connected to {share.OwnerLabel}'s diary (read-only).");
            }

            return new DiaryShareResult(true, null, "Invite accepted.");
        }
        catch
        {
            return new DiaryShareResult(false, null, "Offline or network error while accepting invite.");
        }
    }

    public async Task<List<DiaryShareRecord>> GetMyOutgoingSharesAsync(CancellationToken ct = default)
    {
        if (!_options.IsConfigured || !_auth.IsAuthenticated || _auth.CurrentSession is null)
            return new List<DiaryShareRecord>();

        try
        {
            var url = $"{_options.BaseUrl}/rest/v1/diary_shares?select=*&owner_user_id=eq.{_auth.CurrentSession.UserId}&status=neq.revoked&order=created_at_utc.desc";
            using var req = CreateRequest(HttpMethod.Get, url);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return new List<DiaryShareRecord>();

            return ParseDiaryShares(await resp.Content.ReadAsStringAsync(ct));
        }
        catch
        {
            return new List<DiaryShareRecord>();
        }
    }

    public async Task<List<DiaryShareRecord>> GetDiariesSharedWithMeAsync(CancellationToken ct = default)
    {
        if (!_options.IsConfigured || !_auth.IsAuthenticated || _auth.CurrentSession is null)
            return new List<DiaryShareRecord>();

        try
        {
            var url = $"{_options.BaseUrl}/rest/v1/diary_shares?select=*&viewer_user_id=eq.{_auth.CurrentSession.UserId}&status=eq.accepted&order=created_at_utc.desc";
            using var req = CreateRequest(HttpMethod.Get, url);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return new List<DiaryShareRecord>();

            return ParseDiaryShares(await resp.Content.ReadAsStringAsync(ct));
        }
        catch
        {
            return new List<DiaryShareRecord>();
        }
    }

    public async Task<bool> RevokeDiaryShareAsync(Guid shareId, CancellationToken ct = default)
    {
        if (!_options.IsConfigured || !_auth.IsAuthenticated || _auth.CurrentSession is null)
            return false;

        try
        {
            var url = $"{_options.BaseUrl}/rest/v1/diary_shares?id=eq.{shareId}&owner_user_id=eq.{_auth.CurrentSession.UserId}";
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteString("status", "revoked");
                w.WriteString("updated_at_utc", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                w.WriteEndObject();
            }

            using var req = CreateRequest(HttpMethod.Patch, url, Encoding.UTF8.GetString(ms.ToArray()), prefer: "return=minimal");
            using var resp = await _http.SendAsync(req, ct);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<SharedDiarySnapshot?> LoadSharedDiaryDayAsync(Guid ownerUserId, DateOnly date, bool includeBodyMetrics, CancellationToken ct = default)
    {
        if (!_options.IsConfigured || !_auth.IsAuthenticated)
            return null;

        try
        {
            var dateStr = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            var profileTask = GetJsonAsync($"{_options.BaseUrl}/rest/v1/user_profiles?select=*&user_id=eq.{ownerUserId}&limit=1", ct);
            var slotsTask = GetJsonAsync($"{_options.BaseUrl}/rest/v1/meal_slots?select=*&user_id=eq.{ownerUserId}&is_archived=eq.false&order=sort_order.asc", ct);
            var entriesTask = GetJsonAsync($"{_options.BaseUrl}/rest/v1/food_log_entries?select=*&user_id=eq.{ownerUserId}&date=eq.{dateStr}&is_deleted=eq.false&order=logged_at_utc.asc", ct);
            var waterTask = GetJsonAsync($"{_options.BaseUrl}/rest/v1/water_logs?select=*&user_id=eq.{ownerUserId}&date=eq.{dateStr}&limit=1", ct);
            var bodyTask = includeBodyMetrics
                ? GetJsonAsync($"{_options.BaseUrl}/rest/v1/body_measurements?select=*&user_id=eq.{ownerUserId}&is_deleted=eq.false&order=date.desc,updated_at_utc.desc&limit=1", ct)
                : Task.FromResult<string?>(null);

            await Task.WhenAll(profileTask, slotsTask, entriesTask, waterTask, bodyTask);

            var profile = ParseProfileOrDefault(profileTask.Result);
            var slots = ParseSlots(slotsTask.Result);
            var entries = ParseFoodLogs(entriesTask.Result);
            var water = ParseWaterOrDefault(waterTask.Result, date);
            var latestBody = ParseLatestBody(bodyTask.Result);

            return new SharedDiarySnapshot(profile, slots, entries, water, latestBody);
        }
        catch
        {
            return null;
        }
    }

    private async Task<ShareCreateResult> InsertSharedItemAsync(
        string code,
        Guid ownerUserId,
        string itemType,
        string title,
        string payloadJson,
        CancellationToken ct)
    {
        try
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteString("share_code", code);
                w.WriteString("owner_user_id", ownerUserId.ToString());
                w.WriteString("item_type", itemType);
                w.WriteString("title", title);
                w.WritePropertyName("payload_json");
                using (var payloadDoc = JsonDocument.Parse(payloadJson))
                {
                    payloadDoc.RootElement.WriteTo(w);
                }
                w.WriteEndObject();
            }

            var url = $"{_options.BaseUrl}/rest/v1/shared_items";
            using var req = CreateRequest(HttpMethod.Post, url, Encoding.UTF8.GetString(ms.ToArray()), prefer: "return=minimal");
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
                return new ShareCreateResult(false, null, "Could not create share code.");

            return new ShareCreateResult(true, code, $"Share code {code} created.");
        }
        catch
        {
            return new ShareCreateResult(false, null, "Offline or network error while creating share code.");
        }
    }

    private async Task<string?> GetJsonAsync(string url, CancellationToken ct)
    {
        using var req = CreateRequest(HttpMethod.Get, url);
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadAsStringAsync(ct);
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

    private static string GenerateShareCode(string prefix)
    {
        Span<byte> bytes = stackalloc byte[6];
        RandomNumberGenerator.Fill(bytes);
        var chars = new char[6];
        for (var i = 0; i < 6; i++)
            chars[i] = CodeAlphabet[bytes[i] % CodeAlphabet.Length];
        return $"{prefix}-{new string(chars)}";
    }

    private static string SerializeFoodPayload(FoodItem food)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("name", food.Name.Trim());
            if (!string.IsNullOrWhiteSpace(food.Brand)) w.WriteString("brand", food.Brand.Trim());
            if (!string.IsNullOrWhiteSpace(food.Barcode)) w.WriteString("barcode", food.Barcode.Trim());
            w.WriteNumber("serving_size_g", food.ServingSizeG);
            w.WriteString("serving_description", food.ServingDescription);
            w.WriteString("measurement_unit", food.UnitLabel);
            w.WriteNumber("calories_per_100g", food.CaloriesPer100G);
            w.WriteNumber("fat_per_100g", food.FatPer100G);
            w.WriteNumber("saturated_fat_per_100g", food.SaturatedFatPer100G);
            w.WriteNumber("carbs_per_100g", food.CarbsPer100G);
            w.WriteNumber("sugars_per_100g", food.SugarsPer100G);
            w.WriteNumber("fibre_per_100g", food.FibrePer100G);
            w.WriteNumber("protein_per_100g", food.ProteinPer100G);
            w.WriteNumber("salt_per_100g", food.SaltPer100G);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string SerializeMealPayload(Meal meal)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("name", meal.Name.Trim());
            if (!string.IsNullOrWhiteSpace(meal.Notes)) w.WriteString("notes", meal.Notes.Trim());
            w.WriteNumber("default_servings", meal.DefaultServings);
            w.WritePropertyName("ingredients");
            w.WriteStartArray();
            foreach (var ing in meal.Ingredients)
            {
                w.WriteStartObject();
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
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static FoodItem ParseFoodPayload(JsonElement r) => new()
    {
        Id = Guid.NewGuid(),
        Name = GetString(r, "name", "Shared Food"),
        Brand = GetNullableString(r, "brand"),
        Barcode = GetNullableString(r, "barcode"),
        Source = FoodSource.Custom,
        ServingSizeG = GetDouble(r, "serving_size_g", 100),
        ServingDescription = GetString(r, "serving_description", "100g"),
        MeasurementUnit = FoodItem.NormalizeUnit(GetString(r, "measurement_unit", "g")),
        CaloriesPer100G = GetDouble(r, "calories_per_100g"),
        FatPer100G = GetDouble(r, "fat_per_100g"),
        SaturatedFatPer100G = GetDouble(r, "saturated_fat_per_100g"),
        CarbsPer100G = GetDouble(r, "carbs_per_100g"),
        SugarsPer100G = GetDouble(r, "sugars_per_100g"),
        FibrePer100G = GetDouble(r, "fibre_per_100g"),
        ProteinPer100G = GetDouble(r, "protein_per_100g"),
        SaltPer100G = GetDouble(r, "salt_per_100g")
    };

    private static Meal ParseMealPayload(JsonElement r)
    {
        var mealId = Guid.NewGuid();
        var meal = new Meal
        {
            Id = mealId,
            Name = GetString(r, "name", "Shared Meal"),
            Notes = GetNullableString(r, "notes"),
            DefaultServings = GetDouble(r, "default_servings", 1)
        };
        if (r.TryGetProperty("ingredients", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var ing in arr.EnumerateArray())
            {
                meal.Ingredients.Add(new MealIngredient
                {
                    Id = Guid.NewGuid(),
                    MealId = mealId,
                    FoodItemId = Guid.Empty,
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
        return meal;
    }

    private static List<DiaryShareRecord> ParseDiaryShares(string json)
    {
        var list = new List<DiaryShareRecord>();
        if (string.IsNullOrWhiteSpace(json)) return list;
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
        foreach (var r in doc.RootElement.EnumerateArray())
        {
            list.Add(new DiaryShareRecord(
                GetGuid(r, "id"),
                GetGuid(r, "owner_user_id"),
                GetNullableGuid(r, "viewer_user_id"),
                GetString(r, "invite_code"),
                GetString(r, "owner_label", "Shared Diary"),
                GetBool(r, "share_body_metrics"),
                GetString(r, "status", "pending"),
                GetDateTimeUtc(r, "created_at_utc")));
        }
        return list;
    }

    private static UserProfile ParseProfileOrDefault(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new UserProfile();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            return new UserProfile();
        var r = doc.RootElement[0];
        return new UserProfile
        {
            DailyCalorieGoal = GetDouble(r, "daily_calorie_goal", 2000),
            ProteinGoalG = GetDouble(r, "protein_goal_g", 120),
            CarbsGoalG = GetDouble(r, "carbs_goal_g", 225),
            FatGoalG = GetDouble(r, "fat_goal_g", 65),
            SugarGoalG = GetDouble(r, "sugar_goal_g", 45),
            DailyWaterGoalMl = GetInt(r, "daily_water_goal_ml", 2000),
            UnitSystem = (UnitSystem)GetInt(r, "unit_system")
        };
    }

    private static List<MealSlot> ParseSlots(string? json)
    {
        var list = new List<MealSlot>();
        if (string.IsNullOrWhiteSpace(json)) return list;
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
        foreach (var r in doc.RootElement.EnumerateArray())
        {
            list.Add(new MealSlot
            {
                Id = GetGuid(r, "id"),
                Name = GetString(r, "name"),
                Icon = GetString(r, "icon", "foods"),
                SortOrder = GetInt(r, "sort_order")
            });
        }
        return list;
    }

    private static List<FoodLogEntry> ParseFoodLogs(string? json)
    {
        var list = new List<FoodLogEntry>();
        if (string.IsNullOrWhiteSpace(json)) return list;
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
        foreach (var r in doc.RootElement.EnumerateArray())
        {
            list.Add(new FoodLogEntry
            {
                Id = GetGuid(r, "id"),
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
                SaltG = GetDouble(r, "salt_g")
            });
        }
        return list;
    }

    private static WaterLog ParseWaterOrDefault(string? json, DateOnly date)
    {
        if (string.IsNullOrWhiteSpace(json)) return new WaterLog { Date = date, AmountMl = 0 };
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            return new WaterLog { Date = date, AmountMl = 0 };
        var r = doc.RootElement[0];
        return new WaterLog { Date = date, AmountMl = GetInt(r, "amount_ml") };
    }

    private static BodyMeasurement? ParseLatestBody(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            return null;
        var r = doc.RootElement[0];
        return new BodyMeasurement
        {
            Id = GetGuid(r, "id"),
            Date = GetDateOnly(r, "date"),
            WeightKg = GetNullableDouble(r, "weight_kg"),
            ComputedBmi = GetNullableDouble(r, "computed_bmi"),
            ManualBodyFatPercent = GetNullableDouble(r, "manual_body_fat_percent"),
            ComputedBodyFatPercent = GetNullableDouble(r, "computed_body_fat_percent")
        };
    }

    private static string ExtractPostgrestError(string body, string fallback)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(msg.GetString()))
                return msg.GetString()!;
        }
        catch { }
        return fallback;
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

    private static double GetDouble(JsonElement r, string prop, double fallback = 0) =>
        r.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var v) ? v : fallback;

    private static double? GetNullableDouble(JsonElement r, string prop) =>
        r.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var v) ? v : null;

    private static bool GetBool(JsonElement r, string prop) =>
        r.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.True;

    private static DateOnly GetDateOnly(JsonElement r, string prop) =>
        r.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String && DateOnly.TryParse(el.GetString(), CultureInfo.InvariantCulture, out var d)
            ? d
            : DateOnly.FromDateTime(DateTime.UtcNow);

    private static DateTime GetDateTimeUtc(JsonElement r, string prop) =>
        r.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(el.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
            ? dto.UtcDateTime
            : DateTime.UtcNow;
}
