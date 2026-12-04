using System.Text.Json;
using CalorieTracker.Services;
using Microsoft.JSInterop;

namespace CalorieTracker.Web.Platform;

public sealed class BrowserNotificationBridge : INotificationBridge
{
    private readonly IJSRuntime _js;

    public BrowserNotificationBridge(IJSRuntime js)
    {
        _js = js;
    }

    public async Task<NotificationCapability> GetCapabilityAsync()
    {
        try
        {
            var json = await _js.InvokeAsync<string>("notificationBridge.getCapabilityJson");
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            return new NotificationCapability(
                r.TryGetProperty("isSupported", out var s) && s.ValueKind == JsonValueKind.True,
                r.TryGetProperty("requiresIosHomeScreen", out var i) && i.ValueKind == JsonValueKind.True,
                r.TryGetProperty("permission", out var p) ? p.GetString() ?? "default" : "default",
                r.TryGetProperty("hasPushSubscription", out var h) && h.ValueKind == JsonValueKind.True);
        }
        catch
        {
            return new NotificationCapability(false, false, "unsupported", false);
        }
    }

    public async Task<string> RequestPermissionAsync()
    {
        try
        {
            return await _js.InvokeAsync<string>("notificationBridge.requestPermission");
        }
        catch
        {
            return "denied";
        }
    }

    public async Task<bool> ShowNotificationAsync(string title, string body)
    {
        try
        {
            return await _js.InvokeAsync<bool>("notificationBridge.showNotification", title, body);
        }
        catch
        {
            return false;
        }
    }

    public async Task<WebPushSubscriptionPayload?> SubscribePushAsync(string vapidPublicKey)
    {
        try
        {
            var json = await _js.InvokeAsync<string?>("notificationBridge.subscribePushJson", vapidPublicKey);
            if (string.IsNullOrWhiteSpace(json)) return null;
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            var endpoint = r.TryGetProperty("endpoint", out var e) ? e.GetString() : null;
            var p256dh = r.TryGetProperty("p256dh", out var k) ? k.GetString() : null;
            var auth = r.TryGetProperty("auth", out var a) ? a.GetString() : null;
            if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(p256dh) || string.IsNullOrWhiteSpace(auth))
                return null;
            return new WebPushSubscriptionPayload(endpoint, p256dh, auth);
        }
        catch
        {
            return null;
        }
    }

    public async Task UnsubscribePushAsync()
    {
        try
        {
            await _js.InvokeVoidAsync("notificationBridge.unsubscribePush");
        }
        catch
        {
            // ignore
        }
    }

    public async Task<string> GetLocalTimezoneAsync()
    {
        try
        {
            return await _js.InvokeAsync<string>("notificationBridge.getLocalTimezone");
        }
        catch
        {
            return "UTC";
        }
    }
}
