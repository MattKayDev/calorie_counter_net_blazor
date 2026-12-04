using System.Globalization;
using System.Text;
using CalorieTracker.Domain.Repositories;

namespace CalorieTracker.Services;

public sealed class CsvExportService
{
    private readonly IFoodLogRepository _logRepo;
    private readonly IMealSlotRepository _slotRepo;
    private readonly IBodyMeasurementRepository _bodyRepo;

    public CsvExportService(
        IFoodLogRepository logRepo,
        IMealSlotRepository slotRepo,
        IBodyMeasurementRepository bodyRepo)
    {
        _logRepo = logRepo;
        _slotRepo = slotRepo;
        _bodyRepo = bodyRepo;
    }

    public async Task<byte[]> ExportDiaryCsvAsync(CancellationToken ct = default)
    {
        var slots = (await _slotRepo.GetAllAsync(includeArchived: true, ct))
            .ToDictionary(s => s.Id, s => s.Name);
        var entries = (await _logRepo.GetAllForSyncAsync(null, ct))
            .Where(e => !e.IsDeleted)
            .OrderByDescending(e => e.Date)
            .ThenBy(e => e.LoggedAtUtc)
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine("Date,Meal,Item,Brand,Quantity,Unit,Servings,CaloriesKcal,ProteinG,CarbsG,FatG,SaturatedFatG,SugarsG,FibreG,SaltG");

        foreach (var e in entries)
        {
            var slotName = slots.TryGetValue(e.MealSlotId, out var name) ? name : "Meal";
            sb.Append(Escape(e.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))).Append(',');
            sb.Append(Escape(slotName)).Append(',');
            sb.Append(Escape(e.NameSnapshot)).Append(',');
            sb.Append(Escape(e.BrandSnapshot ?? string.Empty)).Append(',');
            sb.Append(FormatNumber(e.QuantityGrams)).Append(',');
            sb.Append(Escape(e.IsQuickCalorieEntry ? "kcal" : e.UnitLabel)).Append(',');
            sb.Append(FormatNumber(e.Servings)).Append(',');
            sb.Append(FormatNumber(e.CaloriesKcal)).Append(',');
            sb.Append(FormatNumber(e.ProteinG)).Append(',');
            sb.Append(FormatNumber(e.CarbsG)).Append(',');
            sb.Append(FormatNumber(e.FatG)).Append(',');
            sb.Append(FormatNumber(e.SaturatedFatG)).Append(',');
            sb.Append(FormatNumber(e.SugarsG)).Append(',');
            sb.Append(FormatNumber(e.FibreG)).Append(',');
            sb.AppendLine(FormatNumber(e.SaltG));
        }

        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    public async Task<byte[]> ExportBodyMetricsCsvAsync(CancellationToken ct = default)
    {
        var rows = (await _bodyRepo.GetAllAsync(ct))
            .OrderByDescending(m => m.Date)
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine("Date,WeightKg,HeightCm,NeckCm,WaistCm,HipCm,ManualBodyFatPercent,ComputedBodyFatPercent,ComputedBmi,Notes");

        foreach (var m in rows)
        {
            sb.Append(Escape(m.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))).Append(',');
            sb.Append(FormatNullableNumber(m.WeightKg)).Append(',');
            sb.Append(FormatNullableNumber(m.HeightCm)).Append(',');
            sb.Append(FormatNullableNumber(m.NeckCm)).Append(',');
            sb.Append(FormatNullableNumber(m.WaistCm)).Append(',');
            sb.Append(FormatNullableNumber(m.HipCm)).Append(',');
            sb.Append(FormatNullableNumber(m.ManualBodyFatPercent)).Append(',');
            sb.Append(FormatNullableNumber(m.ComputedBodyFatPercent)).Append(',');
            sb.Append(FormatNullableNumber(m.ComputedBmi)).Append(',');
            sb.AppendLine(Escape(m.Notes ?? string.Empty));
        }

        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    private static string FormatNumber(double value) =>
        Math.Round(value, 2).ToString("0.##", CultureInfo.InvariantCulture);

    private static string FormatNullableNumber(double? value) =>
        value.HasValue ? FormatNumber(value.Value) : string.Empty;

    private static string Escape(string value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
        {
            return $"\"{value.Replace("\"", "\"\"")}\"";
        }
        return value;
    }
}
