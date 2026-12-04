using CalorieTracker.Domain.Models;
using CalorieTracker.Domain.Repositories;

namespace CalorieTracker.Services;

public sealed record BarcodeLookupResult(FoodItem? Item, bool FoundLocally);

public interface IFoodLookupService
{
    /// <summary>
    /// Checks local SQLite first; only queries Open Food Facts if missing, then persists locally.
    /// </summary>
    Task<BarcodeLookupResult> LookupByBarcodeAsync(string barcode, CancellationToken ct = default);

    /// <summary>
    /// Immediate local SQLite search.
    /// </summary>
    Task<List<FoodItem>> SearchLocalAsync(string query, int limit = 40, CancellationToken ct = default);

    /// <summary>
    /// Queries Open Food Facts in addition to local search, persists all returned items into SQLite,
    /// and returns a deduplicated merged list.
    /// </summary>
    Task<List<FoodItem>> EnrichFromApiAndMergeAsync(string query, IReadOnlyList<FoodItem> localResults, CancellationToken ct = default);
}

public sealed class FoodLookupService : IFoodLookupService
{
    private readonly IFoodItemRepository _foodRepo;
    private readonly IOpenFoodFactsClient _offClient;
    private readonly ISupabaseFoodCatalogService? _cloudCatalog;

    public FoodLookupService(
        IFoodItemRepository foodRepo,
        IOpenFoodFactsClient offClient,
        ISupabaseFoodCatalogService? cloudCatalog = null)
    {
        _foodRepo = foodRepo;
        _offClient = offClient;
        _cloudCatalog = cloudCatalog;
    }

    public async Task<BarcodeLookupResult> LookupByBarcodeAsync(string barcode, CancellationToken ct = default)
    {
        var clean = barcode.Trim();
        if (string.IsNullOrWhiteSpace(clean))
            return new BarcodeLookupResult(null, false);

        // 1. Local SQLite first
        var local = await _foodRepo.GetByBarcodeAsync(clean, ct);
        if (local is not null)
            return new BarcodeLookupResult(local, FoundLocally: true);

        // 2. Shared Supabase food catalog (fast Postgres hit for guests & signed-in users)
        if (_cloudCatalog is not null)
        {
            var cloudHit = await _cloudCatalog.GetByBarcodeAsync(clean, ct);
            if (cloudHit is not null)
            {
                var savedCloud = await _foodRepo.UpsertAsync(cloudHit, ct);
                return new BarcodeLookupResult(savedCloud, FoundLocally: false);
            }
        }

        // 3. Fallback to Open Food Facts / USDA and cache to both local SQLite and Supabase
        var remote = await _offClient.GetByBarcodeAsync(clean, ct);
        if (remote is null)
            return new BarcodeLookupResult(null, FoundLocally: false);

        var saved = await _foodRepo.UpsertAsync(remote, ct);
        if (_cloudCatalog is not null)
        {
            await _cloudCatalog.CacheSharedFoodsAsync([saved], CancellationToken.None);
        }
        return new BarcodeLookupResult(saved, FoundLocally: false);
    }

    public Task<List<FoodItem>> SearchLocalAsync(string query, int limit = 40, CancellationToken ct = default) =>
        _foodRepo.SearchAsync(query, limit, ct);

    public async Task<List<FoodItem>> EnrichFromApiAndMergeAsync(
        string query,
        IReadOnlyList<FoodItem> localResults,
        CancellationToken ct = default)
    {
        var remoteToCacheLocally = new List<FoodItem>();

        // 1. Query Supabase shared catalog first (fast Postgres search for guests & signed-in users)
        var cloudResults = _cloudCatalog is not null
            ? await _cloudCatalog.SearchByNameAsync(query, limit: 25, ct)
            : new List<FoodItem>();

        if (cloudResults.Count > 0)
            remoteToCacheLocally.AddRange(cloudResults);

        // 2. Also query Open Food Facts + USDA when cloud catalog has fewer than 8 matches
        if (cloudResults.Count < 8)
        {
            var apiResults = await _offClient.SearchByNameAsync(query, pageSize: 20, ct);
            if (apiResults.Count > 0)
            {
                remoteToCacheLocally.AddRange(apiResults);
                if (_cloudCatalog is not null)
                {
                    await _cloudCatalog.CacheSharedFoodsAsync(apiResults, CancellationToken.None);
                }
            }
        }

        if (remoteToCacheLocally.Count == 0)
            return localResults.ToList();

        // Persist newly discovered items into local SQLite so future searches work offline
        await _foodRepo.UpsertManyAsync(remoteToCacheLocally, CancellationToken.None);

        // Merge local + cloud + API items without duplicates
        var seenIds = new HashSet<Guid>();
        var seenBarcodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var merged = new List<FoodItem>();

        foreach (var item in localResults)
        {
            if (seenIds.Add(item.Id))
            {
                if (!string.IsNullOrWhiteSpace(item.Barcode))
                    seenBarcodes.Add(item.Barcode);
                merged.Add(item);
            }
        }

        foreach (var item in remoteToCacheLocally)
        {
            if (!string.IsNullOrWhiteSpace(item.Barcode) && !seenBarcodes.Add(item.Barcode))
                continue;
            if (seenIds.Add(item.Id))
                merged.Add(item);
        }

        return merged;
    }
}
