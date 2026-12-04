using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace CalorieTracker.Services;

public sealed record RecordedError(
    string Area,
    string Message,
    string? Details,
    DateTime OccurredAtUtc);

public sealed record ProblemReportResult(bool Succeeded, string Message);

public interface IErrorLogService
{
    RecordedError? LatestError { get; }
    Task LogErrorAsync(string area, string message, string? details = null, CancellationToken ct = default);
    Task<ProblemReportResult> SubmitProblemReportAsync(
        string description,
        string? contactEmail,
        bool includeLatestError = true,
        CancellationToken ct = default);
}

public sealed class SupabaseErrorLogService : IErrorLogService
{
    private static readonly string[] TechnicalErrorMarkers =
    [
        "column reference",
        "syntax error",
        "violates row-level security",
        "violates check constraint",
        "violates unique constraint",
        "violates foreign key",
        "duplicate key value",
        "null value in column",
        "operator does not exist",
        "invalid input syntax",
        "relation \"",
        "pgrst",
        "42601",
        "42702",
        "23505"
    ];

    private readonly HttpClient _http;
    private readonly SupabaseOptions _options;
    private readonly IAuthService _auth;

    public RecordedError? LatestError { get; private set; }

    public SupabaseErrorLogService(HttpClient http, SupabaseOptions options, IAuthService auth)
    {
        _http = http;
        _options = options;
        _auth = auth;
    }

    public static string SanitizeUserError(string? rawMessage, string fallback)
    {
        if (string.IsNullOrWhiteSpace(rawMessage))
            return fallback;

        var trimmed = rawMessage.Trim();
        foreach (var marker in TechnicalErrorMarkers)
        {
            if (trimmed.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return fallback;
        }
        return trimmed;
    }

    public async Task LogErrorAsync(string area, string message, string? details = null, CancellationToken ct = default)
    {
        var cleanArea = string.IsNullOrWhiteSpace(area) ? "App" : area.Trim();
        var cleanMessage = string.IsNullOrWhiteSpace(message) ? "Unknown error" : Truncate(message.Trim(), 500);
        var cleanDetails = string.IsNullOrWhiteSpace(details) ? null : Truncate(details.Trim(), 2000);
        var now = DateTime.UtcNow;

        LatestError = new RecordedError(cleanArea, cleanMessage, cleanDetails, now);

        if (!_options.IsConfigured) return;

        try
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                if (_auth.CurrentSession is { UserId: var uid })
                    w.WriteString("user_id", uid.ToString());
                else
                    w.WriteNull("user_id");

                w.WriteString("app_version", AppInfo.Version);
                w.WriteString("area", cleanArea);
                w.WriteString("message", cleanMessage);
                if (cleanDetails is not null)
                    w.WriteString("details", cleanDetails);
                else
                    w.WriteNull("details");
                w.WriteString("created_at_utc", now.ToString("O", CultureInfo.InvariantCulture));
                w.WriteEndObject();
            }

            var url = $"{_options.BaseUrl}/rest/v1/app_errors";
            using var req = CreateRequest(HttpMethod.Post, url, Encoding.UTF8.GetString(ms.ToArray()));
            await _http.SendAsync(req, ct);
        }
        catch
        {
            // Never throw from error logging (e.g. when offline)
        }
    }

    public async Task<ProblemReportResult> SubmitProblemReportAsync(
        string description,
        string? contactEmail,
        bool includeLatestError = true,
        CancellationToken ct = default)
    {
        if (!_options.IsConfigured)
            return new ProblemReportResult(false, "Reporting service is not configured.");

        var cleanDesc = description?.Trim() ?? string.Empty;
        if (cleanDesc.Length < 5)
            return new ProblemReportResult(false, "Please describe the problem (at least a few words).");

        var cleanEmail = string.IsNullOrWhiteSpace(contactEmail)
            ? _auth.CurrentSession?.Email
            : contactEmail.Trim();

        var attached = includeLatestError ? LatestError : null;
        var now = DateTime.UtcNow;

        try
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                if (_auth.CurrentSession is { UserId: var uid })
                    w.WriteString("user_id", uid.ToString());
                else
                    w.WriteNull("user_id");

                if (!string.IsNullOrWhiteSpace(cleanEmail))
                    w.WriteString("contact_email", cleanEmail);
                else
                    w.WriteNull("contact_email");

                w.WriteString("app_version", AppInfo.Version);
                w.WriteString("description", Truncate(cleanDesc, 3000));

                if (attached is not null)
                {
                    var combined = string.IsNullOrWhiteSpace(attached.Details)
                        ? attached.Message
                        : $"{attached.Message} | {attached.Details}";
                    w.WriteString("latest_error", Truncate(combined, 2000));
                    w.WriteString("latest_error_area", attached.Area);
                    w.WriteString("latest_error_at_utc", attached.OccurredAtUtc.ToString("O", CultureInfo.InvariantCulture));
                }
                else
                {
                    w.WriteNull("latest_error");
                    w.WriteNull("latest_error_area");
                    w.WriteNull("latest_error_at_utc");
                }

                w.WriteString("status", "open");
                w.WriteString("created_at_utc", now.ToString("O", CultureInfo.InvariantCulture));
                w.WriteEndObject();
            }

            var url = $"{_options.BaseUrl}/rest/v1/problem_reports";
            using var req = CreateRequest(HttpMethod.Post, url, Encoding.UTF8.GetString(ms.ToArray()));
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
                return new ProblemReportResult(false, "Could not send your report right now. Please try again later.");

            return new ProblemReportResult(true, "Thanks! Your report has been sent.");
        }
        catch (HttpRequestException)
        {
            return new ProblemReportResult(false, "You appear to be offline. Connect to the internet to send a report.");
        }
        catch (TaskCanceledException)
        {
            return new ProblemReportResult(false, "Request timed out. Please try again.");
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string url, string jsonBody)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add("apikey", _options.PublishableKey);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Add("Prefer", "return=minimal");

        if (_auth.CurrentSession is { AccessToken.Length: > 0 } session)
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);

        req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        return req;
    }

    private static string Truncate(string text, int maxLen) =>
        text.Length <= maxLen ? text : text[..maxLen];
}
