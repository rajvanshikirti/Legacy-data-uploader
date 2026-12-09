using System.Globalization;
using System.Text.Json;
using FormOCR.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace FormOCR.Api.Services;

public record PredictiveRunRequest(
    string? Scope = null,
    int HorizonDays = 30,
    int ForecastMonths = 3,
    bool SavePredictions = false);

public record RecordOutcomeRequest(string ActualOutcome, string? Notes = null);

public record PredictiveDataAssessmentDto(
    string ActiveScope,
    string ScopeNotice,
    int TotalRecords,
    int DistinctMachines,
    int RecordsWithMachine,
    int RecordsWithValidDate,
    int RecordsWithBreakdownLabel,
    int NormalOperatingRecords,
    int RecordsWithValidDowntime,
    int DistinctMonthlyPeriods,
    List<string> SensorFieldsPresent,
    bool CanEstimateBreakdownRisk,
    bool CanForecastDowntime,
    string BreakdownReadinessReason,
    string DowntimeReadinessReason,
    List<string> MissingPrerequisites,
    List<string> PossibleAnalyses);

public record MachineHealthIndicatorDto(
    string Machine,
    bool IsHistoricalOnly,
    int TotalRecords,
    int BreakdownCount,
    int NormalOperatingCount,
    double BreakdownRate,
    int ValidDowntimeCount,
    double? TotalDowntimeMinutes,
    double? AverageDowntimeMinutes,
    double? MeanTimeBetweenBreakdownsDays,
    string FrequencyTrend,
    List<string> RecurringFailures,
    List<int> SourceFormIds);

public record ModelEvaluationDto(
    string ModelName,
    string ModelVersion,
    bool Trained,
    string StatusNote,
    int TrainCount,
    int HoldoutCount,
    double? ModelAccuracy,
    double? BaselineAccuracy,
    double? ModelPrecision,
    double? ModelRecall,
    double? ModelBrierScore,
    double? BaselineBrierScore,
    double? ModelMae,
    double? BaselineMae,
    double? ModelRmse,
    double? BaselineRmse);

public record BreakdownRiskEstimateDto(
    string Machine,
    int HorizonDays,
    double RiskProbability,
    string RiskLevel,
    string UncertaintyNote,
    List<string> ContributingFactors,
    List<int> SourceFormIds);

public record DowntimeSeriesPointDto(
    string Period,
    bool IsForecast,
    double DowntimeMinutes,
    double? LowerBoundMinutes,
    double? UpperBoundMinutes,
    int RecordCount);

public record DowntimeForecastResultDto(
    bool Supported,
    string StatusNote,
    int ForecastMonths,
    ModelEvaluationDto? Evaluation,
    List<DowntimeSeriesPointDto> Series);

public record MaintenanceRecommendationDto(
    string Severity,
    string Machine,
    string Title,
    string Rationale,
    string ActionSuggestion,
    List<int> SourceFormIds);

public record PredictiveDashboardDto(
    PredictiveDataAssessmentDto Assessment,
    List<MachineHealthIndicatorDto> HealthIndicators,
    bool BreakdownModelSupported,
    int HorizonDays,
    ModelEvaluationDto? BreakdownEvaluation,
    List<BreakdownRiskEstimateDto> BreakdownRisks,
    DowntimeForecastResultDto DowntimeForecast,
    List<MaintenanceRecommendationDto> Recommendations,
    List<string> Limitations,
    List<DetailedRecordDto> SupportingRecords);

public record PredictionHistoryItemDto(
    int Id,
    string Machine,
    string PredictionType,
    string ModelName,
    string ModelVersion,
    string PredictionPeriod,
    DateTime PredictedAt,
    DateTime TargetPeriodStart,
    DateTime TargetPeriodEnd,
    double PredictedValue,
    string RiskLevel,
    string UncertaintyNote,
    List<string> ContributingFactors,
    Dictionary<string, double> EvaluationMetrics,
    List<int> SourceFormIds,
    string? ActualOutcome,
    string? ActualOutcomeNotes,
    DateTime? OutcomeRecordedAt);

public class PredictiveMaintenanceService(FormOcrDbContext db, AnalyticsService analytics)
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly string[] SensorKeywords =
        ["temp", "temperature", "vibration", "pressure", "voltage", "current", "rpm", "torque", "load", "humidity", "hours", "runtime"];

    public async Task<PredictiveDashboardDto> EvaluateAsync(PredictiveRunRequest req, CancellationToken ct = default)
    {
        int horizonDays = Math.Clamp(req.HorizonDays, 7, 180);
        int forecastMonths = Math.Clamp(req.ForecastMonths, 1, 12);

        var dataset = await analytics.AnalyzeDetailedAsync(new AnalyticsFilterRequest(Scope: req.Scope), ct);
        var a = dataset.Analytics;
        var rows = dataset.Records;

        var assessment = BuildAssessment(dataset);
        var indicators = BuildHealthIndicators(rows);

        ModelEvaluationDto? riskEval = null;
        var riskEstimates = new List<BreakdownRiskEstimateDto>();

        if (assessment.CanEstimateBreakdownRisk)
        {
            (riskEval, riskEstimates) = TrainAndPredictBreakdownRisk(rows, horizonDays);
        }

        var downtimeForecast = assessment.CanForecastDowntime
            ? ForecastDowntime(rows, forecastMonths)
            : new DowntimeForecastResultDto(
                false,
                assessment.DowntimeReadinessReason,
                forecastMonths,
                null,
                BuildHistoricalDowntimeSeries(rows));

        var recommendations = BuildRecommendations(assessment, indicators, riskEstimates, downtimeForecast);
        var limitations = BuildLimitations(assessment, riskEval, downtimeForecast);

        if (req.SavePredictions && ((riskEval?.Trained == true && riskEstimates.Count > 0) || downtimeForecast.Supported))
        {
            await PersistPredictionsAsync(riskEval, riskEstimates, downtimeForecast, ct);
        }

        return new PredictiveDashboardDto(
            assessment,
            indicators,
            riskEval?.Trained ?? false,
            horizonDays,
            riskEval,
            riskEstimates,
            downtimeForecast,
            recommendations,
            limitations,
            rows.Take(50).ToList());
    }

    public async Task<List<PredictionHistoryItemDto>> GetHistoryAsync(CancellationToken ct = default)
    {
        var items = await db.PredictionRecords.AsNoTracking()
            .OrderByDescending(p => p.PredictedAt)
            .ThenByDescending(p => p.Id)
            .ToListAsync(ct);

        return items.Select(ToDto).ToList();
    }

    public async Task<PredictionHistoryItemDto?> RecordOutcomeAsync(
        int id,
        string actualOutcome,
        string? notes,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(actualOutcome))
            throw new ArgumentException("Actual outcome is required.");

        var item = await db.PredictionRecords.FirstOrDefaultAsync(p => p.Id == id, ct);
        if (item is null) return null;

        item.ActualOutcome = actualOutcome.Trim();
        item.ActualOutcomeNotes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
        item.OutcomeRecordedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        return ToDto(item);
    }

    private static PredictiveDataAssessmentDto BuildAssessment(ReportDatasetDto dataset)
    {
        var a = dataset.Analytics;
        var rows = dataset.Records;

        var withMachine = rows.Where(r => !string.IsNullOrWhiteSpace(r.Machine)).ToList();
        var datedWithMachine = withMachine.Where(r => r.EventDate.HasValue).ToList();
        int breakdowns = datedWithMachine.Count(r => r.IsBreakdown);
        int normalOps = datedWithMachine.Count(r => !r.IsBreakdown);
        int validDowntime = rows.Count(r => r.DowntimeMinutes.HasValue);

        var distinctMonths = rows
            .Where(r => r.EventDate.HasValue && r.DowntimeMinutes.HasValue)
            .Select(r => r.EventDate!.Value.ToString("yyyy-MM", CultureInfo.InvariantCulture))
            .Distinct()
            .Count();

        var sensorFields = dataset.StandardizedVariables
            .Where(v => v.OccurrenceCount > 0 && SensorKeywords.Any(k =>
                v.OriginalName.Contains(k, StringComparison.OrdinalIgnoreCase)
                || (v.StandardizedName?.Contains(k, StringComparison.OrdinalIgnoreCase) ?? false)))
            .Select(v => v.StandardizedName ?? v.OriginalName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x)
            .ToList();

        var missing = new List<string>();
        if (rows.Count == 0)
            missing.Add("No manufacturing records are present in the selected scope.");
        if (withMachine.Count == 0)
            missing.Add("No machine identifiers were found.");
        if (datedWithMachine.Count < 10)
            missing.Add($"Only {datedWithMachine.Count} dated record(s) with machine IDs exist (need >= 10 for chronological train/holdout ML training).");
        if (breakdowns < 3)
            missing.Add($"Only {breakdowns} dated breakdown event(s) exist (need >= 3 labelled breakdowns to learn breakdown patterns).");
        if (normalOps < 3)
            missing.Add($"Only {normalOps} dated normal/non-breakdown operating record(s) exist (need >= 3 negative examples to avoid predicting every record as a breakdown).");
        if (distinctMonths < 4)
            missing.Add($"Only {distinctMonths} monthly period(s) have valid downtime values (need >= 4 chronological monthly periods for time-series forecasting & holdout evaluation).");
        if (sensorFields.Count == 0)
            missing.Add("No live or historical sensor/condition fields (e.g., vibration, temperature, runtime hours) are present; predictions rely strictly on form log history when sufficient.");

        bool canRisk = datedWithMachine.Count >= 10 && breakdowns >= 3 && normalOps >= 3
            && datedWithMachine.Select(r => r.EventDate!.Value.Date).Distinct().Count() >= 4;
        bool canForecast = distinctMonths >= 4;

        string riskReason = canRisk
            ? $"Ready: {datedWithMachine.Count} dated records ({breakdowns} breakdowns, {normalOps} normal operating records) support chronological Logistic Regression training and holdout validation."
            : $"Insufficient labelled chronological data for ML breakdown risk ({datedWithMachine.Count} dated machine records, {breakdowns} breakdowns, {normalOps} normal operating records).";

        string dtReason = canForecast
            ? $"Ready: {distinctMonths} chronological monthly periods with valid downtime values support time-series forecasting and holdout MAE/RMSE evaluation."
            : $"Insufficient monthly downtime series ({distinctMonths} period(s) with valid downtime; minimum 4 required for train/holdout forecasting).";

        var possible = new List<string>
        {
            "Data completeness & readiness assessment"
        };
        if (withMachine.Count > 0)
            possible.Add("Historical machine health indicators (record counts, failure counts, downtime where available)");
        if (canRisk)
            possible.Add("Chronological Logistic Regression breakdown risk estimation");
        if (canForecast)
            possible.Add("Chronological monthly downtime forecasting with uncertainty bands");

        return new PredictiveDataAssessmentDto(
            a.ActiveScope,
            a.ScopeNotice,
            rows.Count,
            a.MachineBreakdown.Count,
            withMachine.Count,
            a.Accuracy.RecordsWithValidDate,
            rows.Count(r => r.IsBreakdown),
            rows.Count(r => !r.IsBreakdown && !string.IsNullOrWhiteSpace(r.Machine)),
            validDowntime,
            distinctMonths,
            sensorFields,
            canRisk,
            canForecast,
            riskReason,
            dtReason,
            missing,
            possible);
    }

    private static List<MachineHealthIndicatorDto> BuildHealthIndicators(List<DetailedRecordDto> rows)
    {
        return rows.Where(r => !string.IsNullOrWhiteSpace(r.Machine))
            .GroupBy(r => r.Machine!, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var machineName = g.First().Machine!;
                var total = g.Count();
                var breakdowns = g.Where(r => r.IsBreakdown).ToList();
                var bdCount = breakdowns.Count;
                var normalCount = total - bdCount;
                double bdRate = total > 0 ? Math.Round((double)bdCount / total, 3) : 0;

                var validDt = g.Where(r => r.DowntimeMinutes.HasValue).ToList();
                double? totalDt = validDt.Count > 0 ? Math.Round(validDt.Sum(r => r.DowntimeMinutes!.Value), 2) : null;
                double? avgDt = bdCount > 0 && validDt.Count > 0
                    ? Math.Round(totalDt!.Value / bdCount, 2)
                    : validDt.Count > 0 ? Math.Round(totalDt!.Value / validDt.Count, 2) : null;

                var datedBreakdowns = breakdowns
                    .Where(r => r.EventDate.HasValue)
                    .OrderBy(r => r.EventDate!.Value)
                    .ToList();
                double? mtbb = null;
                if (datedBreakdowns.Count >= 2)
                {
                    var gaps = new List<double>();
                    for (int i = 1; i < datedBreakdowns.Count; i++)
                        gaps.Add((datedBreakdowns[i].EventDate!.Value - datedBreakdowns[i - 1].EventDate!.Value).TotalDays);
                    mtbb = Math.Round(gaps.Average(), 1);
                }

                string trend = "Insufficient chronological data";
                var datedAll = g.Where(r => r.EventDate.HasValue).OrderBy(r => r.EventDate!.Value).ToList();
                if (datedAll.Count >= 4 && bdCount > 0)
                {
                    int mid = datedAll.Count / 2;
                    double earlyRate = datedAll.Take(mid).Count(r => r.IsBreakdown) / (double)mid;
                    double lateRate = datedAll.Skip(mid).Count(r => r.IsBreakdown) / (double)(datedAll.Count - mid);
                    double diff = lateRate - earlyRate;
                    trend = diff > 0.15 ? "Increasing" : diff < -0.15 ? "Decreasing" : "Stable";
                }

                var recurring = breakdowns
                    .Where(r => !string.IsNullOrWhiteSpace(r.FailureReason))
                    .GroupBy(r => r.FailureReason!, StringComparer.OrdinalIgnoreCase)
                    .Where(fg => fg.Count() >= 2)
                    .Select(fg => $"{fg.First().FailureReason} ({fg.Count()}x)")
                    .OrderBy(x => x)
                    .ToList();

                return new MachineHealthIndicatorDto(
                    machineName,
                    IsHistoricalOnly: true,
                    total,
                    bdCount,
                    normalCount,
                    bdRate,
                    validDt.Count,
                    totalDt,
                    avgDt,
                    mtbb,
                    trend,
                    recurring,
                    g.Select(r => r.FormId).Distinct().OrderBy(id => id).ToList());
            })
            .OrderByDescending(m => m.BreakdownCount)
            .ThenByDescending(m => m.TotalDowntimeMinutes ?? -1)
            .ThenByDescending(m => m.TotalRecords)
            .ThenBy(m => m.Machine)
            .ToList();
    }

    // Strictly causal chronological Logistic Regression (no data leakage)
    private static (ModelEvaluationDto Eval, List<BreakdownRiskEstimateDto> Estimates) TrainAndPredictBreakdownRisk(
        List<DetailedRecordDto> rows,
        int horizonDays)
    {
        var ordered = rows
            .Where(r => !string.IsNullOrWhiteSpace(r.Machine) && r.EventDate.HasValue)
            .OrderBy(r => r.EventDate!.Value)
            .ThenBy(r => r.FormId)
            .ToList();

        // Causal state per machine updated ONLY AFTER building features for row i
        var priorState = new Dictionary<string, (int Count, int Breakdowns, double DtSum, int DtCount, DateTime? LastBreakdown)>(
            StringComparer.OrdinalIgnoreCase);

        var samples = new List<(DetailedRecordDto Row, double[] Features, double Label)>(ordered.Count);

        foreach (var r in ordered)
        {
            priorState.TryGetValue(r.Machine!, out var st);
            double priorBreakdowns = Math.Min(st.Breakdowns / 5.0, 2.0);
            double priorRate = st.Count > 0 ? (double)st.Breakdowns / st.Count : 0.0;
            double priorAvgDt = st.DtCount > 0 ? Math.Min((st.DtSum / st.DtCount) / 120.0, 2.0) : 0.0;
            double recency = st.LastBreakdown.HasValue
                ? 1.0 / (1.0 + Math.Max(0, (r.EventDate!.Value - st.LastBreakdown.Value).TotalDays) / 30.0)
                : 0.0;
            double isWinter = r.EventDate!.Value.Month is 12 or 1 or 2 ? 1.0 : 0.0;

            samples.Add((r, [priorBreakdowns, priorRate, priorAvgDt, recency, isWinter], r.IsBreakdown ? 1.0 : 0.0));

            priorState[r.Machine!] = (
                st.Count + 1,
                st.Breakdowns + (r.IsBreakdown ? 1 : 0),
                st.DtSum + (r.DowntimeMinutes ?? 0),
                st.DtCount + (r.DowntimeMinutes.HasValue ? 1 : 0),
                r.IsBreakdown ? r.EventDate!.Value : st.LastBreakdown);
        }

        int splitIdx = Math.Max(6, (int)Math.Floor(samples.Count * 0.7));
        if (samples.Count - splitIdx < 3)
            splitIdx = Math.Max(4, samples.Count - 3);

        var train = samples.Take(splitIdx).ToList();
        var holdout = samples.Skip(splitIdx).ToList();

        int trainPos = train.Count(x => x.Label > 0.5);
        int trainNeg = train.Count - trainPos;
        if (trainPos == 0 || trainNeg == 0 || holdout.Count == 0)
        {
            var unready = new ModelEvaluationDto(
                "Logistic Regression (Causal Features)", "lr-v1", false,
                "Chronological training window lacks both breakdown and normal operating examples.",
                train.Count, holdout.Count, null, null, null, null, null, null, null, null, null, null);
            return (unready, []);
        }

        var (wTrain, bTrain) = FitLogisticRegression(train);

        // Simple baseline: predict majority class & constant training breakdown rate
        double baseProb = (double)trainPos / train.Count;
        bool baseClass = baseProb >= 0.5;

        int tp = 0, fp = 0, fn = 0, correct = 0, baseCorrect = 0;
        double brierSum = 0, baseBrierSum = 0;

        foreach (var (_, feat, y) in holdout)
        {
            double p = PredictProb(wTrain, bTrain, feat);
            bool pred = p >= 0.5;
            bool actual = y >= 0.5;

            if (pred == actual) correct++;
            if (baseClass == actual) baseCorrect++;
            if (pred && actual) tp++;
            if (pred && !actual) fp++;
            if (!pred && actual) fn++;

            brierSum += Math.Pow(p - y, 2);
            baseBrierSum += Math.Pow(baseProb - y, 2);
        }

        double modelAcc = Math.Round((double)correct / holdout.Count, 3);
        double baseAcc = Math.Round((double)baseCorrect / holdout.Count, 3);
        double precision = tp + fp > 0 ? Math.Round((double)tp / (tp + fp), 3) : 0.0;
        double recall = tp + fn > 0 ? Math.Round((double)tp / (tp + fn), 3) : 0.0;
        double modelBrier = Math.Round(brierSum / holdout.Count, 4);
        double baseBrier = Math.Round(baseBrierSum / holdout.Count, 4);

        var eval = new ModelEvaluationDto(
            "Logistic Regression (Causal Features)",
            "lr-v1",
            true,
            $"Trained chronologically on earliest {train.Count} records and evaluated on latest {holdout.Count} holdout records.",
            train.Count,
            holdout.Count,
            modelAcc,
            baseAcc,
            precision,
            recall,
            modelBrier,
            baseBrier,
            null, null, null, null);

        // Fit final weights on all available chronological samples for forward risk estimation
        var (wFull, bFull) = FitLogisticRegression(samples);
        var now = DateTime.UtcNow;
        double futureWinter = now.Month is 12 or 1 or 2 ? 1.0 : 0.0;
        string[] featureLabels = ["Prior breakdown count", "Historical breakdown rate", "Prior avg downtime", "Recent breakdown recency", "Winter season"];

        var estimates = new List<BreakdownRiskEstimateDto>();
        foreach (var kv in priorState.OrderBy(k => k.Key))
        {
            var machine = kv.Key;
            var st = kv.Value;

            double[] feat =
            [
                Math.Min(st.Breakdowns / 5.0, 2.0),
                st.Count > 0 ? (double)st.Breakdowns / st.Count : 0.0,
                st.DtCount > 0 ? Math.Min((st.DtSum / st.DtCount) / 120.0, 2.0) : 0.0,
                st.LastBreakdown.HasValue ? 1.0 / (1.0 + Math.Max(0, (now - st.LastBreakdown.Value).TotalDays) / 30.0) : 0.0,
                futureWinter
            ];

            double eventProb = PredictProb(wFull, bFull, feat);
            // Scale single-period risk gently to requested horizon relative to 30-day baseline
            double horizonProb = 1.0 - Math.Pow(1.0 - Math.Clamp(eventProb, 0.01, 0.99), horizonDays / 30.0);
            horizonProb = Math.Round(Math.Clamp(horizonProb, 0.01, 0.99), 3);

            string riskLevel = horizonProb >= 0.65 ? "high" : horizonProb >= 0.35 ? "medium" : "low";

            var factors = new List<(string Label, double Contrib)>();
            for (int k = 0; k < feat.Length; k++)
            {
                double c = wFull[k] * feat[k];
                if (Math.Abs(c) > 0.02)
                    factors.Add(($"{featureLabels[k]} ({(c >= 0 ? "+" : "")}{c:F2})", Math.Abs(c)));
            }
            var topFactors = factors.OrderByDescending(f => f.Contrib).Take(3).Select(f => f.Label).ToList();
            if (topFactors.Count == 0)
                topFactors.Add($"Baseline intercept ({bFull:F2})");

            double uncPct = Math.Round(Math.Sqrt(modelBrier) * 100.0, 1);
            var formIds = ordered.Where(r => string.Equals(r.Machine, machine, StringComparison.OrdinalIgnoreCase))
                .Select(r => r.FormId).Distinct().OrderBy(id => id).ToList();

            estimates.Add(new BreakdownRiskEstimateDto(
                machine,
                horizonDays,
                horizonProb,
                riskLevel,
                $"Holdout Brier={modelBrier:F3} (~±{uncPct}% uncertainty, n={holdout.Count}; probabilistic estimate, not a guarantee)",
                topFactors,
                formIds));
        }

        return (eval, estimates.OrderByDescending(e => e.RiskProbability).ToList());
    }

    private static (double[] Weights, double Bias) FitLogisticRegression(
        List<(DetailedRecordDto Row, double[] Features, double Label)> data)
    {
        int dim = data[0].Features.Length;
        var w = new double[dim];
        double b = 0;
        double lr = 0.25, l2 = 0.01;
        int n = data.Count;

        for (int epoch = 0; epoch < 350; epoch++)
        {
            var gradW = new double[dim];
            double gradB = 0;
            foreach (var (_, x, y) in data)
            {
                double p = PredictProb(w, b, x);
                double err = p - y;
                gradB += err;
                for (int k = 0; k < dim; k++)
                    gradW[k] += err * x[k];
            }

            b -= lr * (gradB / n);
            for (int k = 0; k < dim; k++)
                w[k] -= lr * ((gradW[k] / n) + l2 * w[k]);
        }

        return (w, b);
    }

    private static double PredictProb(double[] w, double b, double[] x)
    {
        double z = b;
        for (int k = 0; k < w.Length; k++) z += w[k] * x[k];
        return 1.0 / (1.0 + Math.Exp(-Math.Clamp(z, -20, 20)));
    }

    private static List<DowntimeSeriesPointDto> BuildHistoricalDowntimeSeries(List<DetailedRecordDto> rows) =>
        rows.Where(r => r.EventDate.HasValue && r.DowntimeMinutes.HasValue)
            .GroupBy(r => r.EventDate!.Value.ToString("yyyy-MM", CultureInfo.InvariantCulture))
            .OrderBy(g => g.Key)
            .Select(g => new DowntimeSeriesPointDto(
                g.Key, false,
                Math.Round(g.Sum(r => r.DowntimeMinutes!.Value), 2),
                null, null, g.Count()))
            .ToList();

    private static DowntimeForecastResultDto ForecastDowntime(List<DetailedRecordDto> rows, int forecastMonths)
    {
        var hist = BuildHistoricalDowntimeSeries(rows);
        int m = hist.Count;
        int trainCount = Math.Max(3, (int)Math.Floor(m * 0.7));
        if (m - trainCount < 1) trainCount = m - 1;
        int holdoutCount = m - trainCount;

        var trainVals = hist.Take(trainCount).Select(p => p.DowntimeMinutes).ToList();
        var holdoutVals = hist.Skip(trainCount).Select(p => p.DowntimeMinutes).ToList();

        var (slopeT, intT) = FitLinearTrend(trainVals);
        double baseMean = trainVals.Average();

        double modelAe = 0, modelSe = 0, baseAe = 0, baseSe = 0;
        for (int i = 0; i < holdoutCount; i++)
        {
            double actual = holdoutVals[i];
            double pred = Math.Max(0, intT + slopeT * (trainCount + i));
            modelAe += Math.Abs(pred - actual);
            modelSe += Math.Pow(pred - actual, 2);
            baseAe += Math.Abs(baseMean - actual);
            baseSe += Math.Pow(baseMean - actual, 2);
        }

        double modelMae = Math.Round(modelAe / holdoutCount, 2);
        double modelRmse = Math.Round(Math.Sqrt(modelSe / holdoutCount), 2);
        double baseMae = Math.Round(baseAe / holdoutCount, 2);
        double baseRmse = Math.Round(Math.Sqrt(baseSe / holdoutCount), 2);

        var eval = new ModelEvaluationDto(
            "OLS Linear Trend Forecast",
            "ts-v1",
            true,
            $"Trained on {trainCount} earliest month(s), evaluated on {holdoutCount} chronological holdout month(s).",
            trainCount, holdoutCount,
            null, null, null, null, null, null,
            modelMae, baseMae, modelRmse, baseRmse);

        var allVals = hist.Select(p => p.DowntimeMinutes).ToList();
        var (slopeF, intF) = FitLinearTrend(allVals);

        var lastPeriod = DateTime.ParseExact(hist[^1].Period + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var series = new List<DowntimeSeriesPointDto>(hist);
        double band = Math.Max(modelRmse * 1.96, 1.0);

        for (int h = 1; h <= forecastMonths; h++)
        {
            var dt = lastPeriod.AddMonths(h);
            double pred = Math.Max(0, Math.Round(intF + slopeF * (allVals.Count - 1 + h), 2));
            double lo = Math.Max(0, Math.Round(pred - band, 2));
            double hi = Math.Round(pred + band, 2);
            series.Add(new DowntimeSeriesPointDto(
                dt.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                true, pred, lo, hi, 0));
        }

        return new DowntimeForecastResultDto(
            true,
            $"Forecasted next {forecastMonths} month(s) from {m} historical month(s); holdout RMSE={modelRmse} min (baseline={baseRmse} min).",
            forecastMonths,
            eval,
            series);
    }

    private static (double Slope, double Intercept) FitLinearTrend(List<double> y)
    {
        int n = y.Count;
        if (n < 2) return (0, n == 1 ? y[0] : 0);

        double meanX = (n - 1) / 2.0;
        double meanY = y.Average();
        double num = 0, den = 0;
        for (int i = 0; i < n; i++)
        {
            double dx = i - meanX;
            num += dx * (y[i] - meanY);
            den += dx * dx;
        }
        double slope = den > 0 ? num / den : 0;
        double intercept = meanY - slope * meanX;
        return (slope, intercept);
    }

    private static List<MaintenanceRecommendationDto> BuildRecommendations(
        PredictiveDataAssessmentDto assessment,
        List<MachineHealthIndicatorDto> indicators,
        List<BreakdownRiskEstimateDto> risks,
        DowntimeForecastResultDto forecast)
    {
        var recs = new List<MaintenanceRecommendationDto>();

        foreach (var r in risks.Where(x => x.RiskLevel == "high"))
        {
            recs.Add(new MaintenanceRecommendationDto(
                "high",
                r.Machine,
                $"Investigate elevated breakdown risk on {r.Machine}",
                $"Model estimates {(r.RiskProbability * 100):0.#}% breakdown risk over next {r.HorizonDays} days ({string.Join(", ", r.ContributingFactors)}).",
                $"Schedule a manual inspection of {r.Machine} and verify recent operating logs before next shift.",
                r.SourceFormIds));
        }

        foreach (var ind in indicators)
        {
            if (ind.RecurringFailures.Count > 0)
            {
                recs.Add(new MaintenanceRecommendationDto(
                    "medium",
                    ind.Machine,
                    $"Review repeated failure patterns on {ind.Machine}",
                    $"Recorded {ind.BreakdownCount} breakdown(s) with recurring cause(s): {string.Join(", ", ind.RecurringFailures)}.",
                    $"Review maintenance history for {ind.Machine} to address root causes of repeated faults.",
                    ind.SourceFormIds));
            }

            if (ind.FrequencyTrend == "Increasing")
            {
                recs.Add(new MaintenanceRecommendationDto(
                    "medium",
                    ind.Machine,
                    $"Investigate rising breakdown trend on {ind.Machine}",
                    $"Breakdown rate increased in the more recent half of chronological records (total {ind.BreakdownCount} breakdown(s), avg downtime {ind.AverageDowntimeMinutes?.ToString("0.#") ?? "N/A"} min).",
                    $"Inspect {ind.Machine} operating conditions and compare recent logs with earlier baseline periods.",
                    ind.SourceFormIds));
            }
        }

        if (!assessment.CanEstimateBreakdownRisk || !assessment.CanForecastDowntime)
        {
            recs.Add(new MaintenanceRecommendationDto(
                "info",
                "Dataset Coverage",
                "Capture breakdown, downtime, and operating-period fields for predictive modeling",
                string.Join(" ", assessment.MissingPrerequisites.Take(3)),
                "Upload and standardize maintenance/breakdown logs alongside normal shift logs (including Machine ID, Event Date, Failure Reason, and Downtime) to unlock ML risk & downtime forecasting.",
                []));
        }

        return recs;
    }

    private static List<string> BuildLimitations(
        PredictiveDataAssessmentDto assessment,
        ModelEvaluationDto? riskEval,
        DowntimeForecastResultDto forecast)
    {
        var list = new List<string>();
        if (assessment.SensorFieldsPresent.Count == 0)
            list.Add("No real-time or historical sensor/condition telemetry (e.g., vibration, temperature, current, runtime hours) is available; historical form logs alone cannot detect sudden physical wear.");
        if (!assessment.CanEstimateBreakdownRisk)
            list.Add(assessment.BreakdownReadinessReason);
        else if (riskEval is not null && riskEval.ModelAccuracy < riskEval.BaselineAccuracy)
            list.Add($"Caution: Logistic Regression holdout accuracy ({riskEval.ModelAccuracy:P1}) did not beat the simple baseline ({riskEval.BaselineAccuracy:P1}); treat risk scores as exploratory indicators only.");

        if (!forecast.Supported)
            list.Add(assessment.DowntimeReadinessReason);
        else if (forecast.Evaluation is not null && forecast.Evaluation.ModelRmse > forecast.Evaluation.BaselineRmse)
            list.Add($"Caution: Linear downtime trend holdout RMSE ({forecast.Evaluation.ModelRmse} min) exceeded the historical mean baseline ({forecast.Evaluation.BaselineRmse} min).");

        list.Add("All outputs are decision-support estimates only—they do not predict failure with certainty and never trigger automated equipment actions.");
        return list;
    }

    private async Task PersistPredictionsAsync(
        ModelEvaluationDto? riskEval,
        List<BreakdownRiskEstimateDto> risks,
        DowntimeForecastResultDto forecast,
        CancellationToken ct)
    {
        var now = DateTime.UtcNow;

        if (riskEval?.Trained == true)
        {
            var evalJson = JsonSerializer.Serialize(new Dictionary<string, double>
            {
                ["accuracy"] = riskEval.ModelAccuracy ?? 0,
                ["baselineAccuracy"] = riskEval.BaselineAccuracy ?? 0,
                ["brierScore"] = riskEval.ModelBrierScore ?? 0
            });

            foreach (var r in risks)
            {
                db.PredictionRecords.Add(new PredictionRecord
                {
                    Machine = r.Machine,
                    PredictionType = "breakdown_risk",
                    ModelName = riskEval.ModelName,
                    ModelVersion = riskEval.ModelVersion,
                    PredictionPeriod = $"Next {r.HorizonDays} days",
                    PredictedAt = now,
                    TargetPeriodStart = now.Date,
                    TargetPeriodEnd = now.Date.AddDays(r.HorizonDays),
                    PredictedValue = r.RiskProbability,
                    RiskLevel = r.RiskLevel,
                    UncertaintyNote = r.UncertaintyNote,
                    ContributingFactorsJson = JsonSerializer.Serialize(r.ContributingFactors),
                    EvaluationMetricsJson = evalJson,
                    SourceFormIdsJson = JsonSerializer.Serialize(r.SourceFormIds)
                });
            }
        }

        if (forecast.Supported && forecast.Evaluation is not null)
        {
            var evalJson = JsonSerializer.Serialize(new Dictionary<string, double>
            {
                ["mae"] = forecast.Evaluation.ModelMae ?? 0,
                ["rmse"] = forecast.Evaluation.ModelRmse ?? 0,
                ["baselineRmse"] = forecast.Evaluation.BaselineRmse ?? 0
            });

            foreach (var pt in forecast.Series.Where(s => s.IsForecast))
            {
                var start = DateTime.ParseExact(pt.Period + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture);
                db.PredictionRecords.Add(new PredictionRecord
                {
                    Machine = "ALL_MACHINES",
                    PredictionType = "downtime_forecast",
                    ModelName = forecast.Evaluation.ModelName,
                    ModelVersion = forecast.Evaluation.ModelVersion,
                    PredictionPeriod = pt.Period,
                    PredictedAt = now,
                    TargetPeriodStart = start,
                    TargetPeriodEnd = start.AddMonths(1).AddDays(-1),
                    PredictedValue = pt.DowntimeMinutes,
                    RiskLevel = "forecast",
                    UncertaintyNote = $"95% band: {pt.LowerBoundMinutes}–{pt.UpperBoundMinutes} min (holdout RMSE={forecast.Evaluation.ModelRmse} min)",
                    ContributingFactorsJson = "[\"Chronological monthly downtime trend\"]",
                    EvaluationMetricsJson = evalJson,
                    SourceFormIdsJson = "[]"
                });
            }
        }

        await db.SaveChangesAsync(ct);
    }

    private static PredictionHistoryItemDto ToDto(PredictionRecord p) => new(
        p.Id,
        p.Machine,
        p.PredictionType,
        p.ModelName,
        p.ModelVersion,
        p.PredictionPeriod,
        p.PredictedAt,
        p.TargetPeriodStart,
        p.TargetPeriodEnd,
        p.PredictedValue,
        p.RiskLevel,
        p.UncertaintyNote,
        Deserialize<List<string>>(p.ContributingFactorsJson) ?? [],
        Deserialize<Dictionary<string, double>>(p.EvaluationMetricsJson) ?? [],
        Deserialize<List<int>>(p.SourceFormIdsJson) ?? [],
        p.ActualOutcome,
        p.ActualOutcomeNotes,
        p.OutcomeRecordedAt);

    private static T? Deserialize<T>(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return default;
        try { return JsonSerializer.Deserialize<T>(json, JsonOpts); }
        catch (JsonException) { return default; }
    }
}
