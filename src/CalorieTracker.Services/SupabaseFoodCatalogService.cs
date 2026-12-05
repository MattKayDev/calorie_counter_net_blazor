using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using CalorieTracker.Domain.Enums;
using CalorieTracker.Domain.Models;
using CalorieTracker.Domain.Repositories;

namespace CalorieTracker.Services;

public interface ISupabaseFoodCatalogService
{
    Task<FoodItem?> GetByBarcodeAsync(string barcode, CancellationToken ct = default);
    Task<List<FoodItem>> SearchByNameAsync(string query, int limit = 25, CancellationToken ct = default);
    Task CacheSharedFoodsAsync(IEnumerable<FoodItem> items, CancellationToken ct = default);
    Task UpsertCustomFoodAsync(FoodItem item, CancellationToken ct = default);
    Task SoftDeleteCustomFoodAsync(Guid id, CancellationToken ct = default);
    Task<int> SyncCustomFoodsAsync(IFoodItemRepository localRepo, CancellationToken ct = default);
}

public sealed class SupabaseFoodCatalogService : ISupabaseFoodCatalogService
{
    private readonly HttpClient _http;
    private readonly SupabaseOptions _options;
    private readonly IAuthService _auth;

    public SupabaseFoodCatalogService(HttpClient http, SupabaseOptions options, IAuthService auth)
    {
        _http = http;
        _options = options;
        _auth = auth;
    }

    public async Task<FoodItem?> GetByBarcodeAsync(string barcode, CancellationToken ct = default)
    {
        if (!_options.IsConfigured) return null;
        var clean = barcode.Trim();
        if (string.IsNullOrWhiteSpace(clean)) return null;

        try
        {
            var url = $"{_options.BaseUrl}/rest/v1/food_items?select=*&barcode=eq.{Uri.EscapeDataString(clean)}&is_deleted=eq.false&limit=1";
            using var req = CreateRequest(HttpMethod.Get, url);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            var body = await resp.Content.ReadAsStringAsync(ct);
            var list = ParseFoodItems(body);
            return list.Count > 0 ? list[0] : null;
        }
        catch
        {
            return null;
        }
    }

    public async Task<List<FoodItem>> SearchByNameAsync(string query, int limit = 25, CancellationToken ct = default)
    {
        if (!_options.IsConfigured) return new List<FoodItem>();
        var sanitized = SanitizePostgrestFilterTerm(query);
        if (sanitized.Length < 2) return new List<FoodItem>();

        try
        {
            var encoded = Uri.EscapeDataString(sanitized);
            var url = $"{_options.BaseUrl}/rest/v1/food_items?select=*&is_deleted=eq.false&or=(name.ilike.*{encoded}*,brand.ilike.*{encoded}*)&order=source.asc,name.asc&limit={limit}";
            using var req = CreateRequest(HttpMethod.Get, url);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return new List<FoodItem>();

            var body = await resp.Content.ReadAsStringAsync(ct);
            return ParseFoodItems(body);
        }
        catch
        {
            return new List<FoodItem>();
        }
    }

    public async Task CacheSharedFoodsAsync(IEnumerable<FoodItem> items, CancellationToken ct = default)
    {
        if (!_options.IsConfigured || !_auth.IsAuthenticated) return;

        var shared = items.Where(i => i.Source != FoodSource.Custom && !i.IsDeleted).ToList();
        if (shared.Count == 0) return;

        // Post one-by-one or in a batch with ignore-duplicates; batching with ignore-duplicates is fast & clean
        try
        {
            var json = SerializeFoodItems(shared, ownerUserId: null);
            var url = $"{_options.BaseUrl}/rest/v1/food_items";
            using var req = CreateRequest(HttpMethod.Post, url, json, prefer: "resolution=ignore-duplicates,return=minimal");
            await _http.SendAsync(req, ct);
        }
        catch
        {
            // Best-effort cloud caching; ignore offline or conflict errors
        }
    }

    public async Task UpsertCustomFoodAsync(FoodItem item, CancellationToken ct = default)
    {
        if (!_options.IsConfigured || !_auth.IsAuthenticated || _auth.CurrentSession is null) return;
        if (item.Source != FoodSource.Custom) return;

        try
        {
            var json = SerializeFoodItems([item], ownerUserId: _auth.CurrentSession.UserId);
            var url = $"{_options.BaseUrl}/rest/v1/food_items?on_conflict=id";
            using var req = CreateRequest(HttpMethod.Post, url, json, prefer: "resolution=merge-duplicates,return=minimal");
            await _http.SendAsync(req, ct);
        }
        catch
        {
            // Best-effort sync; local SQLite remains source of truth offline
        }
    }

    public async Task SoftDeleteCustomFoodAsync(Guid id, CancellationToken ct = default)
    {
        if (!_options.IsConfigured || !_auth.IsAuthenticated || _auth.CurrentSession is null) return;

        try
        {
            var ownerId = _auth.CurrentSession.UserId;
            var url = $"{_options.BaseUrl}/rest/v1/food_items?id=eq.{id}&owner_user_id=eq.{ownerId}";
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms))
            {
                writer.WriteStartObject();
                writer.WriteBoolean("is_deleted", true);
                writer.WriteString("updated_at_utc", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                writer.WriteEndObject();
            }
            var json = Encoding.UTF8.GetString(ms.ToArray());
            using var req = CreateRequest(HttpMethod.Patch, url, json, prefer: "return=minimal");
            await _http.SendAsync(req, ct);
        }
        catch
        {
            // Best-effort sync
        }
    }

    public async Task<int> SyncCustomFoodsAsync(IFoodItemRepository localRepo, CancellationToken ct = default)
    {
        if (!_options.IsConfigured || !_auth.IsAuthenticated || _auth.CurrentSession is null) return 0;

        try
        {
            var ownerId = _auth.CurrentSession.UserId;
            var url = $"{_options.BaseUrl}/rest/v1/food_items?select=*&owner_user_id=eq.{ownerId}&limit=500";
            using var req = CreateRequest(HttpMethod.Get, url);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return 0;

            var body = await resp.Content.ReadAsStringAsync(ct);
            var remoteItems = ParseFoodItems(body);
            var remoteById = remoteItems.ToDictionary(f => f.Id);

            var localItems = await localRepo.GetBySourceAsync(FoodSource.Custom, null, 500, ct);
            var localById = localItems.ToDictionary(f => f.Id);

            var syncedCount = 0;

            // Pull remote -> local (Last-Write-Wins)
            foreach (var remote in remoteItems)
            {
                if (localById.TryGetValue(remote.Id, out var local))
                {
                    if (remote.UpdatedAtUtc > local.UpdatedAtUtc.AddSeconds(1))
                    {
                        if (remote.IsDeleted)
                            await localRepo.SoftDeleteAsync(remote.Id, ct);
                        else
                            await localRepo.UpsertAsync(remote, ct);
                        syncedCount++;
                    }
                }
                else if (!remote.IsDeleted)
                {
                    await localRepo.UpsertAsync(remote, ct);
                    syncedCount++;
                }
            }

            // Push local -> remote (missing remotely or newer locally)
            var toPush = new List<FoodItem>();
            foreach (var local in localItems)
            {
                if (!remoteById.TryGetValue(local.Id, out var remote)
                    || local.UpdatedAtUtc > remote.UpdatedAtUtc.AddSeconds(1))
                {
                    toPush.Add(local);
                }
            }

            if (toPush.Count > 0)
            {
                var json = SerializeFoodItems(toPush, ownerUserId: ownerId);
                var pushUrl = $"{_options.BaseUrl}/rest/v1/food_items?on_conflict=id";
                using var pushReq = CreateRequest(HttpMethod.Post, pushUrl, json, prefer: "resolution=merge-duplicates,return=minimal");
                using var pushResp = await _http.SendAsync(pushReq, ct);
                if (pushResp.IsSuccessStatusCode)
                    syncedCount += toPush.Count;
            }

            return syncedCount;
        }
        catch
        {
            return 0;
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string url, string? jsonBody = null, string? prefer = null)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add("apikey", _options.PublishableKey);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (_auth.CurrentSession is { AccessToken.Length: > 0 } session)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        }

        if (!string.IsNullOrWhiteSpace(prefer))
        {
            req.Headers.Add("Prefer", prefer);
        }

        if (jsonBody is not null)
        {
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        return req;
    }

    private static string SanitizePostgrestFilterTerm(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw.Trim())
        {
            if (ch is ',' or '(' or ')' or '*' or '%' or '"' or '\'') continue;
            sb.Append(ch);
        }
        return sb.ToString().Trim();
    }

    private static string SerializeFoodItems(IReadOnlyList<FoodItem> items, Guid? ownerUserId)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartArray();
            foreach (var item in items)
            {
                writer.WriteStartObject();
                writer.WriteString("id", item.Id.ToString());
                if (ownerUserId.HasValue)
                    writer.WriteString("owner_user_id", ownerUserId.Value.ToString());
                else
                    writer.WriteNull("owner_user_id");

                writer.WriteString("name", item.Name.Trim());
                WriteNullableString(writer, "brand", item.Brand);
                WriteNullableString(writer, "barcode", item.Barcode);
                WriteNullableString(writer, "external_id", item.ExternalId);
                WriteNullableString(writer, "image_url", item.ImageUrl);
                writer.WriteNumber("source", (int)item.Source);
                writer.WriteNumber("serving_size_g", item.ServingSizeG);
                writer.WriteString("serving_description", string.IsNullOrWhiteSpace(item.ServingDescription) ? $"100{item.UnitLabel}" : item.ServingDescription);
                writer.WriteString("measurement_unit", item.UnitLabel);
                writer.WriteNumber("calories_per_100g", item.CaloriesPer100G);
                writer.WriteNumber("fat_per_100g", item.FatPer100G);
                writer.WriteNumber("saturated_fat_per_100g", item.SaturatedFatPer100G);
                writer.WriteNumber("carbs_per_100g", item.CarbsPer100G);
                writer.WriteNumber("sugars_per_100g", item.SugarsPer100G);
                writer.WriteNumber("fibre_per_100g", item.FibrePer100G);
                writer.WriteNumber("protein_per_100g", item.ProteinPer100G);
                writer.WriteNumber("salt_per_100g", item.SaltPer100G);
                writer.WriteBoolean("is_deleted", item.IsDeleted);
                writer.WriteString("updated_at_utc", (item.UpdatedAtUtc == default ? DateTime.UtcNow : item.UpdatedAtUtc).ToString("O", CultureInfo.InvariantCulture));
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void WriteNullableString(Utf8JsonWriter writer, string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            writer.WriteNull(name);
        else
            writer.WriteString(name, value.Trim());
    }

    private static List<FoodItem> ParseFoodItems(string json)
    {
        var result = new List<FoodItem>();
        if (string.IsNullOrWhiteSpace(json)) return result;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return result;

            foreach (var r in doc.RootElement.EnumerateArray())
            {
                if (r.ValueKind != JsonValueKind.Object) continue;
                var id = GetGuid(r, "id");
                var name = GetString(r, "name");
                if (id == Guid.Empty || string.IsNullOrWhiteSpace(name)) continue;

                result.Add(new FoodItem
                {
                    Id = id,
                    Name = name,
                    Brand = GetNullableString(r, "brand"),
                    Barcode = GetNullableString(r, "barcode"),
                    ExternalId = GetNullableString(r, "external_id"),
                    ImageUrl = GetNullableString(r, "image_url"),
                    Source = (FoodSource)GetInt(r, "source"),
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
                    SaltPer100G = GetDouble(r, "salt_per_100g"),
                    IsDeleted = GetBool(r, "is_deleted"),
                    UpdatedAtUtc = GetDateTimeUtc(r, "updated_at_utc")
                });
            }
        }
        catch
        {
            // ignore malformed response
        }
        return result;
    }

    private static Guid GetGuid(JsonElement r, string prop) =>
        r.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String && Guid.TryParse(el.GetString(), out var g)
            ? g
            : Guid.Empty;

    private static string GetString(JsonElement r, string prop, string fallback = "") =>
        r.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() ?? fallback : fallback;

    private static string? GetNullableString(JsonElement r, string prop) =>
        r.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(el.GetString())
            ? el.GetString()
            : null;

    private static int GetInt(JsonElement r, string prop, int fallback = 0) =>
        r.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var v) ? v : fallback;

    private static double GetDouble(JsonElement r, string prop, double fallback = 0) =>
        r.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var v) ? v : fallback;

    private static bool GetBool(JsonElement r, string prop) =>
        r.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.True;

    private static DateTime GetDateTimeUtc(JsonElement r, string prop) =>
        r.TryGetProperty(prop, out var el)
        && el.ValueKind == JsonValueKind.String
        && DateTimeOffset.TryParse(el.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
            ? dto.UtcDateTime
            : DateTime.UtcNow;
}
