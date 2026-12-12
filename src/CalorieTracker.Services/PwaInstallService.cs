namespace CalorieTracker.Services;

public static class WebAccessKeys
{
    public const string GuestOptInKey = "ct.web.guest_opted_in.v1";
}

public static class WebAccessPolicy
{
    public static bool CanAccessApp(
        bool isAuthenticated,
        bool isStandaloneOrNativeApp,
        bool hasWebGuestOptIn,
        string? currentUri)
    {
        if (isAuthenticated || isStandaloneOrNativeApp || hasWebGuestOptIn)
            return true;

        if (!string.IsNullOrWhiteSpace(currentUri) &&
            (currentUri.Contains("?import=", StringComparison.OrdinalIgnoreCase) ||
             currentUri.Contains("&import=", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    public static string? SanitizeReturnUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim().TrimStart('/');
        if (trimmed.Contains("://", StringComparison.Ordinal) ||
            trimmed.StartsWith("//", StringComparison.Ordinal) ||
            trimmed.Contains('\\'))
        {
            return null;
        }

        if (trimmed.Equals("app", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("app/", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("app?", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("foods", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("foods?", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("progress", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("progress?", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("settings", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("settings?", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("shared-diary/", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        return null;
    }
}

public interface IPwaInstallService
{
    Task<bool> ShouldShowIosInstallBannerAsync();
    Task DismissIosInstallBannerAsync();
    Task<bool> IsIosWebAsync();
    Task<bool> ShouldShowIosCameraTipAsync();
    Task DismissIosCameraTipAsync();
    Task<bool> IsStandaloneOrNativeAppAsync();
}

public sealed class NoOpPwaInstallService : IPwaInstallService
{
    public Task<bool> ShouldShowIosInstallBannerAsync() => Task.FromResult(false);
    public Task DismissIosInstallBannerAsync() => Task.CompletedTask;
    public Task<bool> IsIosWebAsync() => Task.FromResult(false);
    public Task<bool> ShouldShowIosCameraTipAsync() => Task.FromResult(false);
    public Task DismissIosCameraTipAsync() => Task.CompletedTask;
    public Task<bool> IsStandaloneOrNativeAppAsync() => Task.FromResult(true);
}
