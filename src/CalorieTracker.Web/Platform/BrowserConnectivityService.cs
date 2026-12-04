using CalorieTracker.Services;
using Microsoft.JSInterop;

namespace CalorieTracker.Web.Platform;

public sealed class BrowserConnectivityService : IConnectivityService, IDisposable
{
    private readonly IJSRuntime _js;
    private DotNetObjectReference<BrowserConnectivityService>? _dotNetRef;
    private bool _watching;

    public bool IsOnline { get; private set; } = true;
    public event Action? ConnectivityChanged;
    public event Action? AppResumed;

    public BrowserConnectivityService(IJSRuntime js)
    {
        _js = js;
    }

    public async Task StartWatchingAsync()
    {
        if (_watching) return;
        _watching = true;
        _dotNetRef?.Dispose();
        _dotNetRef = DotNetObjectReference.Create(this);
        try
        {
            IsOnline = await _js.InvokeAsync<bool>("connectivityBridge.isOnline");
            await _js.InvokeVoidAsync("connectivityBridge.watch", _dotNetRef);
        }
        catch
        {
            // ignore if JS bridge not ready
        }
    }

    [JSInvokable]
    public void OnConnectivityChanged(bool isOnline)
    {
        if (IsOnline == isOnline) return;
        IsOnline = isOnline;
        ConnectivityChanged?.Invoke();
    }

    [JSInvokable]
    public void OnAppResumed()
    {
        AppResumed?.Invoke();
    }

    public void Dispose() => _dotNetRef?.Dispose();
}

public sealed class BrowserLocalStorage : IKeyValueStorage
{
    private readonly IJSRuntime _js;

    public BrowserLocalStorage(IJSRuntime js)
    {
        _js = js;
    }

    public async Task<string?> GetAsync(string key, CancellationToken ct = default)
    {
        try
        {
            return await _js.InvokeAsync<string?>("localStorageBridge.getItem", ct, key);
        }
        catch
        {
            return null;
        }
    }

    public async Task SetAsync(string key, string value, CancellationToken ct = default)
    {
        try
        {
            await _js.InvokeVoidAsync("localStorageBridge.setItem", ct, key, value);
        }
        catch
        {
            // ignore storage quota / private mode errors
        }
    }

    public async Task RemoveAsync(string key, CancellationToken ct = default)
    {
        try
        {
            await _js.InvokeVoidAsync("localStorageBridge.removeItem", ct, key);
        }
        catch
        {
            // ignore
        }
    }
}

public sealed class BrowserClipboardService : IClipboardService
{
    private readonly IJSRuntime _js;

    public BrowserClipboardService(IJSRuntime js)
    {
        _js = js;
    }

    public async Task<bool> CopyTextAsync(string text, CancellationToken ct = default)
    {
        try
        {
            return await _js.InvokeAsync<bool>("clipboardBridge.copyText", ct, text);
        }
        catch
        {
            return false;
        }
    }
}
