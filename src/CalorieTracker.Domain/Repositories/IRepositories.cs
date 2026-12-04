using CalorieTracker.Domain.Enums;
using CalorieTracker.Domain.Models;

namespace CalorieTracker.Domain.Repositories;

public interface IUserProfileRepository
{
    Task<UserProfile> GetOrCreateAsync(CancellationToken ct = default);
    Task SaveAsync(UserProfile profile, CancellationToken ct = default);
    Task SaveFromSyncAsync(UserProfile profile, CancellationToken ct = default);
}

public interface IMealSlotRepository
{
    Task<List<MealSlot>> GetAllAsync(bool includeArchived = false, CancellationToken ct = default);
    Task SaveAsync(MealSlot slot, CancellationToken ct = default);
    Task SaveFromSyncAsync(MealSlot slot, CancellationToken ct = default);
    Task DeleteOrArchiveAsync(Guid id, CancellationToken ct = default);
}

public interface IFoodItemRepository
{
    Task<FoodItem?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<FoodItem?> GetByBarcodeAsync(string barcode, CancellationToken ct = default);
    Task<List<FoodItem>> SearchAsync(string query, int limit = 40, CancellationToken ct = default);
    Task<List<FoodItem>> GetAllAsync(int limit = 100, CancellationToken ct = default);
    Task<List<FoodItem>> GetBySourceAsync(FoodSource source, string? query = null, int limit = 200, CancellationToken ct = default);
    Task<FoodItem> UpsertAsync(FoodItem item, CancellationToken ct = default);
    Task UpsertManyAsync(IEnumerable<FoodItem> items, CancellationToken ct = default);
    Task SoftDeleteAsync(Guid id, CancellationToken ct = default);
}

public interface IMealRepository
{
    Task<List<Meal>> GetAllAsync(CancellationToken ct = default);
    Task<List<Meal>> GetAllForSyncAsync(CancellationToken ct = default);
    Task<Meal?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task SaveAsync(Meal meal, CancellationToken ct = default);
    Task SaveFromSyncAsync(Meal meal, CancellationToken ct = default);
    Task SoftDeleteAsync(Guid id, CancellationToken ct = default);
}

public interface IFoodLogRepository
{
    Task<List<FoodLogEntry>> GetByDateAsync(DateOnly date, CancellationToken ct = default);
    Task<List<FoodLogEntry>> GetByDateRangeAsync(DateOnly from, DateOnly to, CancellationToken ct = default);
    Task<List<FoodLogEntry>> GetAllForSyncAsync(DateOnly? fromDate = null, CancellationToken ct = default);
    Task<Dictionary<DateOnly, double>> GetDailyCalorieTotalsAsync(DateOnly from, DateOnly to, CancellationToken ct = default);
    Task<List<SavedFoodPortion>> GetRecentPortionsForFoodAsync(Guid foodItemId, int limit = 4, CancellationToken ct = default);
    Task SaveAsync(FoodLogEntry entry, CancellationToken ct = default);
    Task SaveFromSyncAsync(FoodLogEntry entry, CancellationToken ct = default);
    Task SoftDeleteAsync(Guid id, CancellationToken ct = default);
}

public interface IBodyMeasurementRepository
{
    Task<List<BodyMeasurement>> GetAllAsync(CancellationToken ct = default);
    Task<List<BodyMeasurement>> GetAllForSyncAsync(DateOnly? fromDate = null, CancellationToken ct = default);
    Task<BodyMeasurement?> GetLatestAsync(CancellationToken ct = default);
    Task SaveAsync(BodyMeasurement measurement, CancellationToken ct = default);
    Task SaveFromSyncAsync(BodyMeasurement measurement, CancellationToken ct = default);
    Task SoftDeleteAsync(Guid id, CancellationToken ct = default);
}

public interface IWaterLogRepository
{
    Task<WaterLog> GetByDateAsync(DateOnly date, CancellationToken ct = default);
    Task<List<WaterLog>> GetAllForSyncAsync(DateOnly? fromDate = null, CancellationToken ct = default);
    Task SaveAsync(WaterLog log, CancellationToken ct = default);
    Task SaveFromSyncAsync(WaterLog log, CancellationToken ct = default);
}

public interface IDatabaseBackupService
{
    Task<long> GetPersonalDatabaseSizeBytesAsync(CancellationToken ct = default);
    Task<long> GetFoodsDatabaseSizeBytesAsync(CancellationToken ct = default);
    Task<byte[]> ExportPersonalSqliteBytesAsync(CancellationToken ct = default);
    Task ImportPersonalSqliteBytesAsync(byte[] sqliteBytes, CancellationToken ct = default);
    Task<byte[]> ExportFoodsSqliteBytesAsync(CancellationToken ct = default);
    Task ImportFoodsSqliteBytesAsync(byte[] sqliteBytes, CancellationToken ct = default);
    Task ClearLocalPersonalAndCustomDataAsync(CancellationToken ct = default);
}
