using CalorieTracker.Services;
using Microsoft.JSInterop;

namespace CalorieTracker.Web.Platform;

public sealed class BrowserPwaInstallService : IPwaInstallService
{
    private const string DismissedKey = "ct.ios.install.dismissed.v1";
    private const string CameraTipDismissedKey = "ct.ios.camera_tip.dismissed.v1";
    private readonly IJSRuntime _js;
    private readonly IKeyValueStorage _storage;

    public BrowserPwaInstallService(IJSRuntime js, IKeyValueStorage storage)
    {
        _js = js;
        _storage = storage;
    }

    public async Task<bool> ShouldShowIosInstallBannerAsync()
    {
        try
        {
            var dismissed = await _storage.GetAsync(DismissedKey);
            if (string.Equals(dismissed, "1", StringComparison.Ordinal))
                return false;

            return await _js.InvokeAsync<bool>("pwaInstallBridge.isIosSafariNonStandalone");
        }
        catch
        {
            return false;
        }
    }

    public Task DismissIosInstallBannerAsync()
    {
        return _storage.SetAsync(DismissedKey, "1");
    }

    public async Task<bool> IsIosWebAsync()
    {
        try
        {
            return await _js.InvokeAsync<bool>("pwaInstallBridge.isIosDevice");
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> ShouldShowIosCameraTipAsync()
    {
        try
        {
            var dismissed = await _storage.GetAsync(CameraTipDismissedKey);
            if (string.Equals(dismissed, "1", StringComparison.Ordinal))
                return false;

            return await IsIosWebAsync();
        }
        catch
        {
            return false;
        }
    }

    public Task DismissIosCameraTipAsync()
    {
        return _storage.SetAsync(CameraTipDismissedKey, "1");
    }

    public async Task<bool> IsStandaloneOrNativeAppAsync()
    {
        try
        {
            return await _js.InvokeAsync<bool>("pwaInstallBridge.isStandaloneOrTwa");
        }
        catch
        {
            return false;
        }
    }
}
