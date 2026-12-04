using CalorieTracker.Data.Sqlite;
using CalorieTracker.Services;
using CalorieTracker.Web;
using CalorieTracker.Web.Platform;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

builder.Services.AddScoped(sp => new HttpClient { BaseAddress = new Uri(builder.HostEnvironment.BaseAddress) });

builder.Services.AddSingleton(new SupabaseOptions
{
    Url = builder.Configuration["Supabase:Url"] ?? string.Empty,
    PublishableKey = builder.Configuration["Supabase:PublishableKey"] ?? string.Empty,
    VapidPublicKey = builder.Configuration["WebPush:VapidPublicKey"] ?? string.Empty
});

// Platform adapters (swappable for .NET MAUI Blazor Hybrid later)
builder.Services.AddScoped<IPersonalSqliteEngine, PersonalBrowserSqliteEngine>();
builder.Services.AddScoped<IFoodsSqliteEngine, FoodsBrowserSqliteEngine>();
builder.Services.AddScoped<IBarcodeScannerService, BrowserBarcodeScannerService>();
builder.Services.AddScoped<IFileDownloadService, BrowserFileDownloadService>();
builder.Services.AddScoped<IThemeService, BrowserThemeService>();
builder.Services.AddScoped<IAppUpdateService, BrowserAppUpdateService>();
builder.Services.AddScoped<IConnectivityService, BrowserConnectivityService>();
builder.Services.AddScoped<IKeyValueStorage, BrowserLocalStorage>();
builder.Services.AddScoped<IClipboardService, BrowserClipboardService>();
builder.Services.AddScoped<IPwaInstallService, BrowserPwaInstallService>();
builder.Services.AddScoped<INotificationBridge, BrowserNotificationBridge>();

// Local SQLite repositories & application services
builder.Services.AddSqliteRepositories();
builder.Services.AddCalorieTrackerServices();

await builder.Build().RunAsync();
