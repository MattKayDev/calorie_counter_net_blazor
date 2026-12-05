using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using CalorieTracker.Domain.Repositories;

namespace CalorieTracker.Services;

public sealed record ReminderSettings(
    bool Enabled,
    string TimeOfDay,
    string Timezone);

public sealed record NotificationCapability(
    bool IsSupported,
    bool RequiresIosHomeScreen,
    string Permission,
    bool HasPushSubscription);

public sealed record WebPushSubscriptionPayload(
    string Endpoint,
    string P256dh,
    string Auth);

public sealed record ReminderActionResult(bool Succeeded, string Message);

public interface INotificationBridge
{
    Task<NotificationCapability> GetCapabilityAsync();
    Task<string> RequestPermissionAsync();
    Task<bool> ShowNotificationAsync(string title, string body);
    Task<WebPushSubscriptionPayload?> SubscribePushAsync(string vapidPublicKey);
    Task UnsubscribePushAsync();
    Task<string> GetLocalTimezoneAsync();
}

public sealed class NoOpNotificationBridge : INotificationBridge
{
    public Task<NotificationCapability> GetCapabilityAsync() =>
        Task.FromResult(new NotificationCapability(false, false, "unsupported", false));
    public Task<string> RequestPermissionAsync() => Task.FromResult("unsupported");
    public Task<bool> ShowNotificationAsync(string title, string body) => Task.FromResult(false);
    public Task<WebPushSubscriptionPayload?> SubscribePushAsync(string vapidPublicKey) => Task.FromResult<WebPushSubscriptionPayload?>(null);
    public Task UnsubscribePushAsync() => Task.CompletedTask;
    public Task<string> GetLocalTimezoneAsync() => Task.FromResult("UTC");
}

public sealed class ReminderNotificationService
{
    private const string SettingsStorageKey = "ct.reminders.settings.v1";
    private const string LastRemindedDateKey = "ct.reminders.last_date.v1";

    private readonly INotificationBridge _bridge;
    private readonly IKeyValueStorage _storage;
    private readonly IFoodLogRepository _logRepo;
    private readonly IAuthService _auth;
    private readonly HttpClient _http;
    private readonly SupabaseOptions _options;

    public ReminderNotificationService(
        INotificationBridge bridge,
        IKeyValueStorage storage,
        IFoodLogRepository logRepo,
        IAuthService auth,
        HttpClient http,
        SupabaseOptions options)
    {
        _bridge = bridge;
        _storage = storage;
        _logRepo = logRepo;
        _auth = auth;
        _http = http;
        _options = options;
    }

    public bool HasServerPushConfigured => _options.HasWebPushVapidKey;

    public Task<NotificationCapability> GetCapabilityAsync() => _bridge.GetCapabilityAsync();

    public async Task<ReminderSettings> GetSettingsAsync(CancellationToken ct = default)
    {
        var raw = await _storage.GetAsync(SettingsStorageKey, ct);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            try
            {
                using var doc = JsonDocument.Parse(raw);
                var r = doc.RootElement;
                var enabled = r.TryGetProperty("enabled", out var e) && e.ValueKind == JsonValueKind.True;
                var time = r.TryGetProperty("timeOfDay", out var t) && t.ValueKind == JsonValueKind.String
                    ? NormalizeTime(t.GetString())
                    : "19:00";
                var tz = r.TryGetProperty("timezone", out var z) && z.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(z.GetString())
                    ? z.GetString()!
                    : "UTC";
                return new ReminderSettings(enabled, time, tz);
            }
            catch
            {
                // fall back to defaults
            }
        }

        var localTz = await _bridge.GetLocalTimezoneAsync();
        return new ReminderSettings(false, "19:00", localTz);
    }

    public async Task<ReminderActionResult> SaveReminderAsync(bool enabled, string timeOfDay, CancellationToken ct = default)
    {
        var normalizedTime = NormalizeTime(timeOfDay);

        if (!enabled)
        {
            var offTz = await _bridge.GetLocalTimezoneAsync();
            await SaveSettingsLocalAsync(new ReminderSettings(false, normalizedTime, offTz), ct);
            await _bridge.UnsubscribePushAsync();
            await DisableCloudSubscriptionsAsync(ct);
            return new ReminderActionResult(true, "Daily logging reminders turned off.");
        }

        // Request permission FIRST before any other awaits so iOS Safari/PWA preserves the user gesture
        var permission = await _bridge.RequestPermissionAsync();
        var cap = await _bridge.GetCapabilityAsync();

        if (cap.RequiresIosHomeScreen)
        {
            return new ReminderActionResult(false, "On iPhone/iPad, tap Share → Add to Home Screen first to enable PWA notifications (iOS 16.4+).");
        }

        if (!cap.IsSupported)
        {
            return new ReminderActionResult(false, "Notifications are not supported in this browser.");
        }

        if (!string.Equals(permission, "granted", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(cap.Permission, "granted", StringComparison.OrdinalIgnoreCase))
        {
            return new ReminderActionResult(false, "Notification permission was not granted. Enable notifications for Calorie Tracker in your browser or device Settings.");
        }

        var tz = await _bridge.GetLocalTimezoneAsync();
        await SaveSettingsLocalAsync(new ReminderSettings(true, normalizedTime, tz), ct);

        if (_options.HasWebPushVapidKey && _auth.IsAuthenticated)
        {
            var sub = await _bridge.SubscribePushAsync(_options.VapidPublicKey);
            if (sub is not null)
            {
                await UpsertCloudSubscriptionAsync(sub, normalizedTime, tz, ct);
                return new ReminderActionResult(true, $"Daily Web Push reminder saved for {normalizedTime} ({tz}).");
            }
        }

        return new ReminderActionResult(true, $"Daily reminder saved for {normalizedTime} ({tz}).");
    }

    public async Task<ReminderActionResult> SendTestNotificationAsync()
    {
        var cap = await _bridge.GetCapabilityAsync();
        if (cap.RequiresIosHomeScreen)
            return new ReminderActionResult(false, "Add Calorie Tracker to your iPhone Home Screen first to test iOS PWA notifications.");
        if (!cap.IsSupported)
            return new ReminderActionResult(false, "Notifications are not supported in this browser.");

        if (!string.Equals(cap.Permission, "granted", StringComparison.OrdinalIgnoreCase))
        {
            var perm = await _bridge.RequestPermissionAsync();
            if (!string.Equals(perm, "granted", StringComparison.OrdinalIgnoreCase))
                return new ReminderActionResult(false, "Please allow notifications first.");
        }

        var sent = await _bridge.ShowNotificationAsync(
            "Calorie Tracker Reminder",
            "Notifications are working! We'll remind you to log your daily meals.");
        return sent
            ? new ReminderActionResult(true, "Test notification sent!")
            : new ReminderActionResult(false, "Could not display notification right now.");
    }

    public async Task CheckLocalReminderIfDueAsync(CancellationToken ct = default)
    {
        try
        {
            var settings = await GetSettingsAsync(ct);
            if (!settings.Enabled) return;

            var cap = await _bridge.GetCapabilityAsync();
            if (!cap.IsSupported || !string.Equals(cap.Permission, "granted", StringComparison.OrdinalIgnoreCase))
                return;

            var today = DateOnly.FromDateTime(DateTime.Today);
            var todayStr = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var lastDate = await _storage.GetAsync(LastRemindedDateKey, ct);
            if (string.Equals(lastDate, todayStr, StringComparison.Ordinal))
                return;

            if (!TimeOnly.TryParseExact(settings.TimeOfDay, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var targetTime))
                return;

            if (TimeOnly.FromDateTime(DateTime.Now) < targetTime)
                return;

            var todayEntries = await _logRepo.GetByDateAsync(today, ct);
            if (todayEntries.Count > 0)
            {
                await _storage.SetAsync(LastRemindedDateKey, todayStr, ct);
                return;
            }

            if (await _bridge.ShowNotificationAsync(
                "Don't forget to log today's meals",
                "Tap to open your Calorie Tracker diary and keep your streak going."))
            {
                await _storage.SetAsync(LastRemindedDateKey, todayStr, ct);
            }
        }
        catch
        {
            // never block app startup
        }
    }

    private async Task SaveSettingsLocalAsync(ReminderSettings s, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteBoolean("enabled", s.Enabled);
            writer.WriteString("timeOfDay", s.TimeOfDay);
            writer.WriteString("timezone", s.Timezone);
            writer.WriteEndObject();
        }
        await _storage.SetAsync(SettingsStorageKey, Encoding.UTF8.GetString(ms.ToArray()), ct);
    }

    private async Task UpsertCloudSubscriptionAsync(WebPushSubscriptionPayload sub, string timeOfDay, string timezone, CancellationToken ct)
    {
        if (!_options.IsConfigured || _auth.CurrentSession is null) return;
        try
        {
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms))
            {
                writer.WriteStartObject();
                writer.WriteString("user_id", _auth.CurrentSession.UserId.ToString());
                writer.WriteString("endpoint", sub.Endpoint);
                writer.WriteString("p256dh", sub.P256dh);
                writer.WriteString("auth", sub.Auth);
                writer.WriteString("reminder_time", timeOfDay);
                writer.WriteString("timezone", timezone);
                writer.WriteBoolean("enabled", true);
                writer.WriteString("updated_at_utc", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                writer.WriteEndObject();
            }

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{_options.BaseUrl}/rest/v1/push_subscriptions?on_conflict=endpoint");
            req.Headers.Add("apikey", _options.PublishableKey);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _auth.CurrentSession.AccessToken);
            req.Headers.Add("Prefer", "resolution=merge-duplicates,return=minimal");
            req.Content = new StringContent(Encoding.UTF8.GetString(ms.ToArray()), Encoding.UTF8, "application/json");
            await _http.SendAsync(req, ct);
        }
        catch
        {
            // ignore offline errors; local preference is already saved
        }
    }

    private async Task DisableCloudSubscriptionsAsync(CancellationToken ct)
    {
        if (!_options.IsConfigured || _auth.CurrentSession is null) return;
        try
        {
            using var req = new HttpRequestMessage(
                HttpMethod.Patch,
                $"{_options.BaseUrl}/rest/v1/push_subscriptions?user_id=eq.{_auth.CurrentSession.UserId}");
            req.Headers.Add("apikey", _options.PublishableKey);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _auth.CurrentSession.AccessToken);
            req.Headers.Add("Prefer", "return=minimal");
            req.Content = new StringContent("{\"enabled\":false}", Encoding.UTF8, "application/json");
            await _http.SendAsync(req, ct);
        }
        catch
        {
            // ignore offline errors
        }
    }

    private static string NormalizeTime(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)
            && TimeOnly.TryParseExact(value.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
        {
            return t.ToString("HH:mm", CultureInfo.InvariantCulture);
        }
        return "19:00";
    }
}
