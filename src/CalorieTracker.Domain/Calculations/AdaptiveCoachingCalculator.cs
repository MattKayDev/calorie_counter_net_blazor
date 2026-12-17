using CalorieTracker.Domain.Models;

namespace CalorieTracker.Domain.Calculations;

public sealed record AdaptiveCoachingResult(
    bool HasEnoughData,
    int LoggedFoodDays,
    int RequiredFoodDays,
    int WeighInCount,
    int RequiredWeighIns,
    int WeightSpanDays,
    int RequiredSpanDays,
    double? AverageDailyIntakeKcal,
    double? ObservedWeeklyChangeKg,
    double? TargetWeeklyChangeKg,
    double? EstimatedAdaptiveTdeeKcal,
    double? RecommendedDailyKcal,
    double CurrentDailyGoalKcal,
    string Headline,
    string Summary);

/// <summary>
/// Computes a weekly adaptive calorie coaching check-in by comparing actual logged
/// daily calorie intake against real observed weight trend over the last 14–21 days.
/// </summary>
public static class AdaptiveCoachingCalculator
{
    public const int WindowDays = 21;
    public const int MinFoodDays = 7;
    public const int MinWeighIns = 2;
    public const int MinSpanDays = 6;
    private const double MinValidDayKcal = 500.0;
    private const double KcalPerKg = 7700.0;
    private const double MaxAdjustmentPerCheckInKcal = 300.0;

    public static AdaptiveCoachingResult Evaluate(
        UserProfile profile,
        IReadOnlyList<FoodLogEntry> logs,
        IReadOnlyList<BodyMeasurement> measurements,
        DateOnly today)
    {
        var windowStart = today.AddDays(-(WindowDays - 1));

        // Group non-deleted food logs by day within window, ignoring partial/empty days (< 500 kcal)
        var dailyTotals = logs
            .Where(l => !l.IsDeleted && l.Date >= windowStart && l.Date <= today)
            .GroupBy(l => l.Date)
            .Select(g => new { Date = g.Key, TotalKcal = g.Sum(x => x.CaloriesKcal) })
            .Where(x => x.TotalKcal >= MinValidDayKcal)
            .OrderBy(x => x.Date)
            .ToList();

        var weighIns = measurements
            .Where(m => m.WeightKg is > 20 and < 400 && m.Date >= windowStart && m.Date <= today)
            .OrderBy(m => m.Date)
            .ToList();

        var spanDays = weighIns.Count >= 2
            ? weighIns[^1].Date.DayNumber - weighIns[0].Date.DayNumber
            : 0;

        if (dailyTotals.Count < MinFoodDays || weighIns.Count < MinWeighIns || spanDays < MinSpanDays)
        {
            var missing = new List<string>();
            if (dailyTotals.Count < MinFoodDays)
            {
                var needDays = MinFoodDays - dailyTotals.Count;
                missing.Add($"{needDays} more logged food day{(needDays == 1 ? "" : "s")}");
            }
            if (weighIns.Count < MinWeighIns)
            {
                var needW = MinWeighIns - weighIns.Count;
                missing.Add($"{needW} more weigh-in{(needW == 1 ? "" : "s")}");
            }
            else if (spanDays < MinSpanDays)
            {
                var needSpan = MinSpanDays - spanDays;
                missing.Add($"weigh-ins at least {MinSpanDays} days apart ({needSpan} more day{(needSpan == 1 ? "" : "s")})");
            }

            return new AdaptiveCoachingResult(
                HasEnoughData: false,
                LoggedFoodDays: dailyTotals.Count,
                RequiredFoodDays: MinFoodDays,
                WeighInCount: weighIns.Count,
                RequiredWeighIns: MinWeighIns,
                WeightSpanDays: spanDays,
                RequiredSpanDays: MinSpanDays,
                AverageDailyIntakeKcal: dailyTotals.Count > 0 ? Math.Round(dailyTotals.Average(d => d.TotalKcal), 0) : null,
                ObservedWeeklyChangeKg: null,
                TargetWeeklyChangeKg: null,
                EstimatedAdaptiveTdeeKcal: null,
                RecommendedDailyKcal: null,
                CurrentDailyGoalKcal: profile.DailyCalorieGoal,
                Headline: "Building your baseline",
                Summary: $"Log {string.Join(" and ", missing)} over the past {WindowDays} days to unlock your first adaptive calorie check-in.");
        }

        var avgIntake = dailyTotals.Average(d => d.TotalKcal);

        // Compute robust weekly weight change (kg/week) using ordinary least-squares slope when 3+ weigh-ins exist,
        // or direct delta for 2 weigh-ins, to smooth out day-to-day water fluctuations.
        double observedWeeklyChangeKg;
        if (weighIns.Count >= 3)
        {
            var x0 = weighIns[0].Date.DayNumber;
            var xs = weighIns.Select(w => (double)(w.Date.DayNumber - x0)).ToArray();
            var ys = weighIns.Select(w => w.WeightKg!.Value).ToArray();
            var meanX = xs.Average();
            var meanY = ys.Average();
            var num = 0.0;
            var den = 0.0;
            for (var i = 0; i < xs.Length; i++)
            {
                num += (xs[i] - meanX) * (ys[i] - meanY);
                den += (xs[i] - meanX) * (xs[i] - meanX);
            }
            var dailySlopeKg = den > 0.0001 ? num / den : 0.0;
            observedWeeklyChangeKg = dailySlopeKg * 7.0;
        }
        else
        {
            var deltaKg = weighIns[^1].WeightKg!.Value - weighIns[0].WeightKg!.Value;
            observedWeeklyChangeKg = deltaKg / spanDays * 7.0;
        }

        // Clamp extreme outlier weigh-in swings to keep recommendations sane
        observedWeeklyChangeKg = Math.Clamp(observedWeeklyChangeKg, -2.0, 2.0);

        // True expenditure: Intake - daily energy stored/lost
        var dailyBalanceKcal = observedWeeklyChangeKg * KcalPerKg / 7.0;
        var adaptiveTdee = Math.Clamp(avgIntake - dailyBalanceKcal, 1100.0, 5500.0);

        // Determine desired weekly direction from profile goal weight & weekly pace
        var latestWeight = weighIns[^1].WeightKg!.Value;
        var paceMag = Math.Clamp(Math.Abs(profile.WeeklyWeightChangeKg), 0.1, 1.0);
        double targetWeeklyChangeKg;
        if (profile.GoalWeightKg is double goalWeight && Math.Abs(goalWeight - latestWeight) >= 0.2)
        {
            targetWeeklyChangeKg = goalWeight < latestWeight ? -paceMag : paceMag;
        }
        else
        {
            targetWeeklyChangeKg = 0.0; // Maintain current weight
        }

        var rawTargetKcal = adaptiveTdee + (targetWeeklyChangeKg * KcalPerKg / 7.0);
        // Gentle weekly guardrail: cap single check-in change to ±300 kcal from current goal
        var clampedDelta = Math.Clamp(rawTargetKcal - profile.DailyCalorieGoal, -MaxAdjustmentPerCheckInKcal, MaxAdjustmentPerCheckInKcal);
        var recommendedKcal = Math.Clamp(
            Math.Round((profile.DailyCalorieGoal + clampedDelta) / 10.0) * 10.0,
            1200.0,
            4500.0);

        var diffFromCurrent = recommendedKcal - profile.DailyCalorieGoal;
        string headline;
        string summary;
        var paceText = observedWeeklyChangeKg switch
        {
            < -0.05 => $"lost {Math.Abs(observedWeeklyChangeKg):0.00} kg/wk",
            > 0.05 => $"gained {observedWeeklyChangeKg:0.00} kg/wk",
            _ => "maintained weight"
        };

        if (Math.Abs(diffFromCurrent) < 25)
        {
            headline = "Right on track";
            summary = $"You averaged {avgIntake:0} kcal/day and {paceText}. Your estimated expenditure is ~{adaptiveTdee:0} kcal/day — keep your current {profile.DailyCalorieGoal:0} kcal target.";
        }
        else if (diffFromCurrent > 0)
        {
            headline = $"Recommended: +{diffFromCurrent:0} kcal/day";
            summary = $"You averaged {avgIntake:0} kcal/day and {paceText}. Your real expenditure is ~{adaptiveTdee:0} kcal/day — we suggest raising your daily target to {recommendedKcal:0} kcal.";
        }
        else
        {
            headline = $"Recommended: {diffFromCurrent:0} kcal/day";
            summary = $"You averaged {avgIntake:0} kcal/day and {paceText}. Your real expenditure is ~{adaptiveTdee:0} kcal/day — we suggest nudging your daily target to {recommendedKcal:0} kcal.";
        }

        return new AdaptiveCoachingResult(
            HasEnoughData: true,
            LoggedFoodDays: dailyTotals.Count,
            RequiredFoodDays: MinFoodDays,
            WeighInCount: weighIns.Count,
            RequiredWeighIns: MinWeighIns,
            WeightSpanDays: spanDays,
            RequiredSpanDays: MinSpanDays,
            AverageDailyIntakeKcal: Math.Round(avgIntake, 0),
            ObservedWeeklyChangeKg: Math.Round(observedWeeklyChangeKg, 2),
            TargetWeeklyChangeKg: Math.Round(targetWeeklyChangeKg, 2),
            EstimatedAdaptiveTdeeKcal: Math.Round(adaptiveTdee, 0),
            RecommendedDailyKcal: recommendedKcal,
            CurrentDailyGoalKcal: profile.DailyCalorieGoal,
            Headline: headline,
            Summary: summary);
    }
}
