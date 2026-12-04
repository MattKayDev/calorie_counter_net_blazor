using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace CalorieTracker.Services;

public interface IConnectivityService
{
    bool IsOnline { get; }
    event Action? ConnectivityChanged;
    event Action? AppResumed;
    Task StartWatchingAsync();
}

public interface IKeyValueStorage
{
    Task<string?> GetAsync(string key, CancellationToken ct = default);
    Task SetAsync(string key, string value, CancellationToken ct = default);
    Task RemoveAsync(string key, CancellationToken ct = default);
}

public sealed class SupabaseOptions
{
    public string Url { get; set; } = string.Empty;
    public string PublishableKey { get; set; } = string.Empty;
    public string VapidPublicKey { get; set; } = string.Empty;

    public string BaseUrl => Url.Trim().TrimEnd('/');
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Url) && !string.IsNullOrWhiteSpace(PublishableKey);
    public bool HasWebPushVapidKey => !string.IsNullOrWhiteSpace(VapidPublicKey);
}

public enum AccountTier
{
    Guest = 0,
    Free = 1,
    Pro = 2
}

public sealed record AuthSession(
    Guid UserId,
    string Email,
    string AccessToken,
    string RefreshToken,
    DateTime ExpiresAtUtc,
    AccountTier Tier);

public sealed record AuthResult(
    bool Succeeded,
    bool RequiresEmailConfirmation,
    string Message,
    AuthSession? Session = null);

public interface IAuthService
{
    bool IsConfigured { get; }
    bool IsAuthenticated { get; }
    AuthSession? CurrentSession { get; }
    AccountTier CurrentTier { get; }
    event Action? AuthStateChanged;

    Task InitializeAsync(CancellationToken ct = default);
    Task<AuthResult> SignUpAsync(string email, string password, CancellationToken ct = default);
    Task<AuthResult> VerifyEmailOtpAsync(string email, string code, CancellationToken ct = default);
    Task<AuthResult> SignInAsync(string email, string password, CancellationToken ct = default);
    Task<AuthResult> SendPasswordResetAsync(string email, CancellationToken ct = default);
    Task<AuthResult> VerifyRecoveryOtpAndResetPasswordAsync(string email, string code, string newPassword, CancellationToken ct = default);
    Task<AuthResult> ChangePasswordAsync(string newPassword, CancellationToken ct = default);
    Task<AuthResult> DeleteAccountAsync(CancellationToken ct = default);
    Task<AuthResult> RefreshEntitlementAsync(CancellationToken ct = default);
    Task SignOutAsync(CancellationToken ct = default);
}

public sealed class SupabaseAuthService : IAuthService
{
    private const string SessionStorageKey = "ct.supabase.session.v1";

    private readonly HttpClient _http;
    private readonly SupabaseOptions _options;
    private readonly IKeyValueStorage _storage;
    private bool _initialized;

    public bool IsConfigured => _options.IsConfigured;
    public bool IsAuthenticated => CurrentSession is not null;
    public AuthSession? CurrentSession { get; private set; }
    public AccountTier CurrentTier => CurrentSession?.Tier ?? AccountTier.Guest;

    public event Action? AuthStateChanged;

    public SupabaseAuthService(HttpClient http, SupabaseOptions options, IKeyValueStorage storage)
    {
        _http = http;
        _options = options;
        _storage = storage;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (_initialized) return;
        _initialized = true;

        var raw = await _storage.GetAsync(SessionStorageKey, ct);
        if (string.IsNullOrWhiteSpace(raw)) return;

        var restored = DeserializeSession(raw);
        if (restored is null)
        {
            await _storage.RemoveAsync(SessionStorageKey, ct);
            return;
        }

        CurrentSession = restored;
        NotifyChanged();

        if (!IsConfigured) return;

        if (restored.ExpiresAtUtc <= DateTime.UtcNow.AddMinutes(2))
        {
            await RefreshSessionTokenAsync(restored, ct);
        }

        if (CurrentSession is not null)
        {
            await RefreshEntitlementInternalAsync(ct);
        }
    }

    public async Task<AuthResult> SignUpAsync(string email, string password, CancellationToken ct = default)
    {
        if (!IsConfigured)
            return new AuthResult(false, false, "Cloud account service is not configured.");

        var cleanEmail = email.Trim();
        if (string.IsNullOrWhiteSpace(cleanEmail) || !cleanEmail.Contains('@'))
            return new AuthResult(false, false, "Please enter a valid email address.");
        if (string.IsNullOrWhiteSpace(password) || password.Length < 6)
            return new AuthResult(false, false, "Password must be at least 6 characters.");

        try
        {
            using var req = CreateRequest(
                HttpMethod.Post,
                $"{_options.BaseUrl}/auth/v1/signup",
                BuildJsonBody(("email", cleanEmail), ("password", password)));

            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return new AuthResult(false, false, ExtractErrorMessage(body, "Could not create account."));

            var parsed = ParseSessionFromAuthResponse(body, cleanEmail);
            if (parsed is not null)
            {
                var tier = await FetchEntitlementTierAsync(parsed.UserId, parsed.AccessToken, ct);
                var session = parsed with { Tier = tier };
                await SetSessionAsync(session, ct);
                return new AuthResult(true, false, "Account created and signed in.", session);
            }

            return new AuthResult(
                true,
                true,
                "Check your email for a 6-digit verification code (or confirmation link) to finish signing up.");
        }
        catch (HttpRequestException)
        {
            return new AuthResult(false, false, "You appear to be offline. Connect to the internet to create an account.");
        }
        catch (TaskCanceledException)
        {
            return new AuthResult(false, false, "Request timed out. Please check your connection and try again.");
        }
    }

    public async Task<AuthResult> VerifyEmailOtpAsync(string email, string code, CancellationToken ct = default)
    {
        if (!IsConfigured)
            return new AuthResult(false, false, "Cloud account service is not configured.");

        var cleanEmail = email.Trim();
        var cleanCode = code.Trim();
        if (string.IsNullOrWhiteSpace(cleanEmail) || string.IsNullOrWhiteSpace(cleanCode))
            return new AuthResult(false, false, "Enter both your email and the verification code.");

        try
        {
            using var req = CreateRequest(
                HttpMethod.Post,
                $"{_options.BaseUrl}/auth/v1/verify",
                BuildJsonBody(("email", cleanEmail), ("token", cleanCode), ("type", "signup")));

            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return new AuthResult(false, false, ExtractErrorMessage(body, "Invalid or expired verification code."));

            var parsed = ParseSessionFromAuthResponse(body, cleanEmail);
            if (parsed is null)
                return new AuthResult(false, false, "Email verified, please sign in with your password.");

            var tier = await FetchEntitlementTierAsync(parsed.UserId, parsed.AccessToken, ct);
            var session = parsed with { Tier = tier };
            await SetSessionAsync(session, ct);
            return new AuthResult(true, false, "Email verified and signed in.", session);
        }
        catch (HttpRequestException)
        {
            return new AuthResult(false, false, "You appear to be offline. Connect to the internet and try again.");
        }
        catch (TaskCanceledException)
        {
            return new AuthResult(false, false, "Request timed out. Please try again.");
        }
    }

    public async Task<AuthResult> SignInAsync(string email, string password, CancellationToken ct = default)
    {
        if (!IsConfigured)
            return new AuthResult(false, false, "Cloud account service is not configured.");

        var cleanEmail = email.Trim();
        if (string.IsNullOrWhiteSpace(cleanEmail) || string.IsNullOrWhiteSpace(password))
            return new AuthResult(false, false, "Please enter your email and password.");

        try
        {
            using var req = CreateRequest(
                HttpMethod.Post,
                $"{_options.BaseUrl}/auth/v1/token?grant_type=password",
                BuildJsonBody(("email", cleanEmail), ("password", password)));

            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return new AuthResult(false, false, ExtractErrorMessage(body, "Invalid email or password."));

            var parsed = ParseSessionFromAuthResponse(body, cleanEmail);
            if (parsed is null)
                return new AuthResult(false, false, "Unexpected response from authentication service.");

            var tier = await FetchEntitlementTierAsync(parsed.UserId, parsed.AccessToken, ct);
            var session = parsed with { Tier = tier };
            await SetSessionAsync(session, ct);
            return new AuthResult(true, false, "Signed in.", session);
        }
        catch (HttpRequestException)
        {
            return new AuthResult(false, false, "You appear to be offline. Connect to the internet to sign in.");
        }
        catch (TaskCanceledException)
        {
            return new AuthResult(false, false, "Request timed out. Please check your connection and try again.");
        }
    }

    public async Task<AuthResult> SendPasswordResetAsync(string email, CancellationToken ct = default)
    {
        if (!IsConfigured)
            return new AuthResult(false, false, "Cloud account service is not configured.");

        var cleanEmail = email.Trim();
        if (string.IsNullOrWhiteSpace(cleanEmail) || !cleanEmail.Contains('@'))
            return new AuthResult(false, false, "Please enter a valid email address.");

        try
        {
            using var req = CreateRequest(
                HttpMethod.Post,
                $"{_options.BaseUrl}/auth/v1/recover",
                BuildJsonBody(("email", cleanEmail)));

            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return new AuthResult(false, false, ExtractErrorMessage(body, "Could not send password reset code."));

            return new AuthResult(
                true,
                true,
                "Check your email for a 6-digit password reset code.");
        }
        catch (HttpRequestException)
        {
            return new AuthResult(false, false, "You appear to be offline. Connect to the internet to reset your password.");
        }
        catch (TaskCanceledException)
        {
            return new AuthResult(false, false, "Request timed out. Please check your connection and try again.");
        }
    }

    public async Task<AuthResult> VerifyRecoveryOtpAndResetPasswordAsync(string email, string code, string newPassword, CancellationToken ct = default)
    {
        if (!IsConfigured)
            return new AuthResult(false, false, "Cloud account service is not configured.");

        var cleanEmail = email.Trim();
        var cleanCode = code.Trim();
        if (string.IsNullOrWhiteSpace(cleanEmail) || string.IsNullOrWhiteSpace(cleanCode))
            return new AuthResult(false, false, "Enter both your email and the 6-digit reset code.");
        if (string.IsNullOrWhiteSpace(newPassword) || newPassword.Length < 6)
            return new AuthResult(false, false, "New password must be at least 6 characters.");

        try
        {
            using var verifyReq = CreateRequest(
                HttpMethod.Post,
                $"{_options.BaseUrl}/auth/v1/verify",
                BuildJsonBody(("email", cleanEmail), ("token", cleanCode), ("type", "recovery")));

            using var verifyResp = await _http.SendAsync(verifyReq, ct);
            var verifyBody = await verifyResp.Content.ReadAsStringAsync(ct);
            if (!verifyResp.IsSuccessStatusCode)
                return new AuthResult(false, false, ExtractErrorMessage(verifyBody, "Invalid or expired reset code."));

            var parsed = ParseSessionFromAuthResponse(verifyBody, cleanEmail);
            if (parsed is null)
                return new AuthResult(false, false, "Could not verify recovery session. Please request a new code.");

            using var updateReq = CreateRequest(
                HttpMethod.Put,
                $"{_options.BaseUrl}/auth/v1/user",
                BuildJsonBody(("password", newPassword)),
                parsed.AccessToken);

            using var updateResp = await _http.SendAsync(updateReq, ct);
            var updateBody = await updateResp.Content.ReadAsStringAsync(ct);
            if (!updateResp.IsSuccessStatusCode)
                return new AuthResult(false, false, ExtractErrorMessage(updateBody, "Could not update password."));

            var tier = await FetchEntitlementTierAsync(parsed.UserId, parsed.AccessToken, ct);
            var session = parsed with { Tier = tier };
            await SetSessionAsync(session, ct);
            return new AuthResult(true, false, "Password updated and signed in.", session);
        }
        catch (HttpRequestException)
        {
            return new AuthResult(false, false, "You appear to be offline. Connect to the internet and try again.");
        }
        catch (TaskCanceledException)
        {
            return new AuthResult(false, false, "Request timed out. Please try again.");
        }
    }

    public async Task<AuthResult> ChangePasswordAsync(string newPassword, CancellationToken ct = default)
    {
        if (CurrentSession is null)
            return new AuthResult(false, false, "Sign in required to change your password.");
        if (!IsConfigured)
            return new AuthResult(false, false, "Cloud account service is not configured.");
        if (string.IsNullOrWhiteSpace(newPassword) || newPassword.Length < 6)
            return new AuthResult(false, false, "New password must be at least 6 characters.");

        try
        {
            if (CurrentSession.ExpiresAtUtc <= DateTime.UtcNow.AddMinutes(2))
            {
                await RefreshSessionTokenAsync(CurrentSession, ct);
                if (CurrentSession is null)
                    return new AuthResult(false, false, "Your session expired. Please sign in again.");
            }

            using var req = CreateRequest(
                HttpMethod.Put,
                $"{_options.BaseUrl}/auth/v1/user",
                BuildJsonBody(("password", newPassword)),
                CurrentSession.AccessToken);

            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return new AuthResult(false, false, ExtractErrorMessage(body, "Could not update password."));

            return new AuthResult(true, false, "Password updated successfully.", CurrentSession);
        }
        catch (HttpRequestException)
        {
            return new AuthResult(false, false, "You appear to be offline. Connect to the internet to change your password.");
        }
        catch (TaskCanceledException)
        {
            return new AuthResult(false, false, "Request timed out. Please try again.");
        }
    }

    public async Task<AuthResult> DeleteAccountAsync(CancellationToken ct = default)
    {
        if (CurrentSession is null)
            return new AuthResult(false, false, "Not signed in.");
        if (!IsConfigured)
            return new AuthResult(false, false, "Cloud account service is not configured.");

        try
        {
            if (CurrentSession.ExpiresAtUtc <= DateTime.UtcNow.AddMinutes(2))
            {
                await RefreshSessionTokenAsync(CurrentSession, ct);
                if (CurrentSession is null)
                    return new AuthResult(false, false, "Your session expired. Please sign in again before deleting your account.");
            }

            using var req = CreateRequest(
                HttpMethod.Post,
                $"{_options.BaseUrl}/rest/v1/rpc/delete_own_account",
                "{}",
                CurrentSession.AccessToken);

            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return new AuthResult(false, false, ExtractErrorMessage(body, "Could not delete your cloud account right now."));

            CurrentSession = null;
            await _storage.RemoveAsync(SessionStorageKey, ct);
            NotifyChanged();
            return new AuthResult(true, false, "Your cloud account and cloud data have been permanently deleted.");
        }
        catch (HttpRequestException)
        {
            return new AuthResult(false, false, "You appear to be offline. Connect to the internet to delete your account.");
        }
        catch (TaskCanceledException)
        {
            return new AuthResult(false, false, "Request timed out. Please try again.");
        }
    }

    public async Task<AuthResult> RefreshEntitlementAsync(CancellationToken ct = default)
    {
        if (CurrentSession is null)
            return new AuthResult(false, false, "Not signed in.");
        if (!IsConfigured)
            return new AuthResult(false, false, "Cloud account service is not configured.");

        try
        {
            if (CurrentSession.ExpiresAtUtc <= DateTime.UtcNow.AddMinutes(2))
            {
                await RefreshSessionTokenAsync(CurrentSession, ct);
                if (CurrentSession is null)
                    return new AuthResult(false, false, "Your session expired. Please sign in again.");
            }

            var updated = await RefreshEntitlementInternalAsync(ct);
            return updated
                ? new AuthResult(true, false, $"Account status refreshed ({FormatTierName(CurrentTier)}).", CurrentSession)
                : new AuthResult(false, false, "Could not reach server right now. Keeping cached status.", CurrentSession);
        }
        catch (HttpRequestException)
        {
            return new AuthResult(false, false, "Offline — keeping cached account status.", CurrentSession);
        }
    }

    public async Task SignOutAsync(CancellationToken ct = default)
    {
        var session = CurrentSession;
        CurrentSession = null;
        await _storage.RemoveAsync(SessionStorageKey, ct);
        NotifyChanged();

        if (session is not null && IsConfigured && !string.IsNullOrWhiteSpace(session.AccessToken))
        {
            try
            {
                using var req = CreateRequest(
                    HttpMethod.Post,
                    $"{_options.BaseUrl}/auth/v1/logout",
                    null,
                    session.AccessToken);
                await _http.SendAsync(req, ct);
            }
            catch
            {
                // Local sign-out already succeeded; ignore offline/network errors
            }
        }
    }

    public static string FormatTierName(AccountTier tier) => tier switch
    {
        AccountTier.Pro => "Pro Sync",
        AccountTier.Free => "Free Sync",
        _ => "Guest (Local Only)"
    };

    private async Task RefreshSessionTokenAsync(AuthSession existing, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(existing.RefreshToken)) return;

        try
        {
            using var req = CreateRequest(
                HttpMethod.Post,
                $"{_options.BaseUrl}/auth/v1/token?grant_type=refresh_token",
                BuildJsonBody(("refresh_token", existing.RefreshToken)));

            using var resp = await _http.SendAsync(req, ct);
            if (resp.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                CurrentSession = null;
                await _storage.RemoveAsync(SessionStorageKey, ct);
                NotifyChanged();
                return;
            }

            if (!resp.IsSuccessStatusCode) return;

            var body = await resp.Content.ReadAsStringAsync(ct);
            var refreshed = ParseSessionFromAuthResponse(body, existing.Email);
            if (refreshed is not null)
            {
                await SetSessionAsync(refreshed with { Tier = existing.Tier }, ct);
            }
        }
        catch
        {
            // Keep cached session when offline so user stays signed in locally
        }
    }

    private async Task<bool> RefreshEntitlementInternalAsync(CancellationToken ct)
    {
        if (CurrentSession is null) return false;
        try
        {
            var tier = await FetchEntitlementTierAsync(CurrentSession.UserId, CurrentSession.AccessToken, ct);
            if (tier != CurrentSession.Tier)
            {
                await SetSessionAsync(CurrentSession with { Tier = tier }, ct);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task<AccountTier> FetchEntitlementTierAsync(Guid userId, string accessToken, CancellationToken ct)
    {
        try
        {
            var url = $"{_options.BaseUrl}/rest/v1/user_entitlements?select=tier,valid_until&user_id=eq.{userId}";
            using var req = CreateRequest(HttpMethod.Get, url, null, accessToken);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
                return AccountTier.Free;

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
            {
                var row = doc.RootElement[0];
                var tierStr = row.TryGetProperty("tier", out var t) && t.ValueKind == JsonValueKind.String
                    ? t.GetString()
                    : null;

                if (string.Equals(tierStr, "pro", StringComparison.OrdinalIgnoreCase))
                {
                    if (row.TryGetProperty("valid_until", out var vu)
                        && vu.ValueKind == JsonValueKind.String
                        && DateTimeOffset.TryParse(vu.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var validUntil)
                        && validUntil <= DateTimeOffset.UtcNow)
                    {
                        return AccountTier.Free;
                    }
                    return AccountTier.Pro;
                }
            }
            return AccountTier.Free;
        }
        catch
        {
            return CurrentSession?.Tier ?? AccountTier.Free;
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string url, string? jsonBody = null, string? bearerToken = null)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add("apikey", _options.PublishableKey);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (!string.IsNullOrWhiteSpace(bearerToken))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }

        if (jsonBody is not null)
        {
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        return req;
    }

    private async Task SetSessionAsync(AuthSession session, CancellationToken ct)
    {
        CurrentSession = session;
        await _storage.SetAsync(SessionStorageKey, SerializeSession(session), ct);
        NotifyChanged();
    }

    private void NotifyChanged() => AuthStateChanged?.Invoke();

    private static string BuildJsonBody(params (string Key, string Value)[] pairs)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            foreach (var (key, value) in pairs)
            {
                writer.WriteString(key, value);
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static AuthSession? ParseSessionFromAuthResponse(string json, string fallbackEmail)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            // Supabase /signup may return { "session": { ... }, "user": { ... } } or flat { "access_token": ... }
            var sessionEl = root.TryGetProperty("session", out var nested) && nested.ValueKind == JsonValueKind.Object
                ? nested
                : root;

            if (!sessionEl.TryGetProperty("access_token", out var atEl) || atEl.ValueKind != JsonValueKind.String)
                return null;
            var accessToken = atEl.GetString();
            if (string.IsNullOrWhiteSpace(accessToken))
                return null;

            var refreshToken = sessionEl.TryGetProperty("refresh_token", out var rtEl) && rtEl.ValueKind == JsonValueKind.String
                ? rtEl.GetString() ?? string.Empty
                : string.Empty;

            DateTime expiresAtUtc;
            if (sessionEl.TryGetProperty("expires_at", out var eaEl) && eaEl.ValueKind == JsonValueKind.Number && eaEl.TryGetInt64(out var unixSec))
            {
                expiresAtUtc = DateTimeOffset.FromUnixTimeSeconds(unixSec).UtcDateTime;
            }
            else if (sessionEl.TryGetProperty("expires_in", out var eiEl) && eiEl.ValueKind == JsonValueKind.Number && eiEl.TryGetInt64(out var sec))
            {
                expiresAtUtc = DateTime.UtcNow.AddSeconds(sec);
            }
            else
            {
                expiresAtUtc = DateTime.UtcNow.AddHours(1);
            }

            JsonElement userEl = default;
            var hasUser = (sessionEl.TryGetProperty("user", out userEl) && userEl.ValueKind == JsonValueKind.Object)
                || (root.TryGetProperty("user", out userEl) && userEl.ValueKind == JsonValueKind.Object);

            var userId = Guid.Empty;
            var email = fallbackEmail;
            if (hasUser)
            {
                if (userEl.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                    Guid.TryParse(idEl.GetString(), out userId);
                if (userEl.TryGetProperty("email", out var emEl) && emEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(emEl.GetString()))
                    email = emEl.GetString()!;
            }

            if (userId == Guid.Empty) return null;

            return new AuthSession(userId, email, accessToken, refreshToken, expiresAtUtc, AccountTier.Free);
        }
        catch
        {
            return null;
        }
    }

    private static string ExtractErrorMessage(string body, string fallback)
    {
        if (string.IsNullOrWhiteSpace(body)) return fallback;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in new[] { "msg", "error_description", "message", "error" })
                {
                    if (root.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String)
                    {
                        var text = el.GetString();
                        if (!string.IsNullOrWhiteSpace(text)) return text;
                    }
                }
            }
        }
        catch
        {
            // ignore non-JSON body
        }
        return fallback;
    }

    private static string SerializeSession(AuthSession s)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("userId", s.UserId.ToString());
            writer.WriteString("email", s.Email);
            writer.WriteString("accessToken", s.AccessToken);
            writer.WriteString("refreshToken", s.RefreshToken);
            writer.WriteString("expiresAtUtc", s.ExpiresAtUtc.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteNumber("tier", (int)s.Tier);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static AuthSession? DeserializeSession(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (!r.TryGetProperty("userId", out var idEl) || !Guid.TryParse(idEl.GetString(), out var userId))
                return null;
            var email = r.TryGetProperty("email", out var emEl) ? emEl.GetString() ?? string.Empty : string.Empty;
            var accessToken = r.TryGetProperty("accessToken", out var atEl) ? atEl.GetString() ?? string.Empty : string.Empty;
            var refreshToken = r.TryGetProperty("refreshToken", out var rtEl) ? rtEl.GetString() ?? string.Empty : string.Empty;
            if (string.IsNullOrWhiteSpace(accessToken)) return null;

            var expiresAtUtc = r.TryGetProperty("expiresAtUtc", out var expEl)
                && DateTime.TryParse(expEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)
                ? dt.ToUniversalTime()
                : DateTime.UtcNow.AddMinutes(-1);

            var tier = r.TryGetProperty("tier", out var tEl) && tEl.TryGetInt32(out var tierInt)
                ? (AccountTier)tierInt
                : AccountTier.Free;

            return new AuthSession(userId, email, accessToken, refreshToken, expiresAtUtc, tier);
        }
        catch
        {
            return null;
        }
    }
}
