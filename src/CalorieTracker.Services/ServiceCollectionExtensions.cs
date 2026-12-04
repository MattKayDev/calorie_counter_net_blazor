using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CalorieTracker.Services;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddCalorieTrackerServices(this IServiceCollection services)
    {
        services.AddScoped<IOpenFoodFactsClient, OpenFoodFactsClient>();
        services.AddScoped<IFoodLookupService, FoodLookupService>();
        services.AddScoped<DiaryService>();
        services.AddScoped<CsvExportService>();
        services.AddScoped<AppLayoutState>();
        services.TryAddScoped<IPwaInstallService, NoOpPwaInstallService>();
        services.TryAddScoped<INotificationBridge, NoOpNotificationBridge>();
        services.AddScoped<ReminderNotificationService>();
        services.AddScoped<IAuthService, SupabaseAuthService>();
        services.AddScoped<IErrorLogService, SupabaseErrorLogService>();
        services.AddScoped<ISupabaseFoodCatalogService, SupabaseFoodCatalogService>();
        services.AddScoped<IPersonalSyncService, SupabasePersonalSyncService>();
        services.AddScoped<ISupabaseSharingService, SupabaseSharingService>();
        return services;
    }
}
