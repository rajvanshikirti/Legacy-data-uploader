using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using FormOCR.Api.Data;
using FormOCR.Core;
using Microsoft.EntityFrameworkCore;

namespace FormOCR.Api.Services;

public record AnalyticsFilterRequest(
    string? Scope = null,        // "integrated" or "verified"
    string? Machine = null,
    DateTime? DateFrom = null,
    DateTime? DateTo = null,
    string? FailureType = null,
    string? Department = null,
    string? Shift = null,
    string? CustomField = null,
    string? CustomValue = null);

public record AnalyticsFilterOptionsDto(
    List<string> Machines,
    List<string> FailureTypes,
    List<string> Departments,
    List<string> Shifts,
    List<string> AvailableVariables);

public record MachineAnalyticsDto(
    string Machine,
    int TotalRecords,
    int BreakdownCount,
    int ValidDowntimeCount,
    int MissingDowntimeCount,
    double TotalDowntimeMinutes,
    double? AverageDowntimeMinutes,
    List<int> SourceFormIds);

public record FailureAnalyticsDto(
    string FailureType,
    int Count,
    bool IsRepeated,
    double? TotalDowntimeMinutes,
    List<string> Machines,
    List<int> SourceFormIds);

public record TimeTrendPointDto(
    string Period,
    int TotalRecords,
    int BreakdownCount,
    double TotalDowntimeMinutes,
    int ValidDowntimeCount,
    List<int> SourceFormIds);

public record EraMetricsDto(
    string Label,
    int RecordCount,
    int BreakdownCount,
    int ValidDowntimeCount,
    double TotalDowntimeMinutes,
    double? AverageDowntimeMinutes,
    List<string> TopMachines,
    List<string> TopFailures);

public record HistoricalComparisonDto(
    bool IsCompatible,
    string Message,
    int CutoffYear,
    EraMetricsDto Historical,
    EraMetricsDto Current,
    double? BreakdownDeltaPercent,
    double? DowntimeDeltaPercent,
    List<string> RecurringMachines,
    List<string> SharedFailureTypes);

public record DynamicNumericSummaryDto(
    string VariableName,
    int ValidCount,
    int MissingCount,
    double Sum,
    double Average,
    double Min,
    double Max,
    List<int> SourceFormIds);

public record AnalyticsAccuracyDto(
    int RawSourceRows,
    int DeduplicatedRecords,
    int DuplicatesExcluded,
    List<int> ExcludedDuplicateFormIds,
    int FilteredRecords,
    int RecordsWithValidDate,
    int RecordsExcludedInvalidOrMissingDate,
    int IdentifiableBreakdowns,
    int RecordsWithValidDowntime,
    int RecordsWithMissingDowntime,
    List<int> TracedFormIds);

public record AnalyticsSummaryDto(
    int TotalRecordsAnalysed,
    int TotalFormsAnalysed,
    int TotalBreakdowns,
    bool HasBreakdownData,
    double TotalDowntimeMinutes,
    bool HasDowntimeData,
    double? AverageDowntimeMinutes,
    string? MostAffectedMachine,
    string? MostCommonFailure);

public record SeasonalBreakdownDto(
    string Season,
    int TotalRecords,
    int BreakdownCount,
    double TotalDowntimeMinutes,
    int ValidDowntimeCount,
    List<string> Machines,
    List<int> SourceFormIds);

public record RecurringMachineDto(
    string Machine,
    int BreakdownCount,
    double TotalDowntimeMinutes,
    List<string> RepeatedFailures,
    List<int> SourceFormIds);

public record AnomalyFindingDto(
    string Metric,
    string ScopeLabel,
    double Value,
    double BaselineMean,
    double ZScore,
    string Description,
    int SourceFormId,
    string SourceFileName);

public record DetailedFieldPairDto(
    string OriginalName,
    string StandardizedName,
    string Value,
    string DataType,
    double? Confidence,
    int Page,
    bool Labeled);

public record DetailedRecordDto(
    int FormId,
    string FileName,
    string SourceType,
    DateTime ProcessedAt,
    DateTime? EventDate,
    string? Machine,
    string? FailureReason,
    double? DowntimeMinutes,
    string? Department,
    string? Shift,
    bool IsBreakdown,
    List<DetailedFieldPairDto> FieldPairs);

public record ReportDatasetDto(
    AnalyticsResponseDto Analytics,
    List<DetailedRecordDto> Records,
    List<IntegrationRuleDto> StandardizedVariables);

public record AnalyticsResponseDto(
    string ActiveScope,
    string ScopeNotice,
    int IntegratedLogCount,
    int VerifiedFormCount,
    AnalyticsSummaryDto Summary,
    AnalyticsAccuracyDto Accuracy,
    AnalyticsFilterOptionsDto Filters,
    List<MachineAnalyticsDto> MachineBreakdown,
    List<FailureAnalyticsDto> FailureDistribution,
    List<TimeTrendPointDto> MonthlyTrends,
    List<TimeTrendPointDto> QuarterlyTrends,
    List<TimeTrendPointDto> YearlyTrends,
    HistoricalComparisonDto HistoricalVsCurrent,
    List<DynamicNumericSummaryDto> NumericVariableSummaries,
    List<string> Notices,
    List<SeasonalBreakdownDto>? SeasonalTrends = null,
    List<RecurringMachineDto>? RecurringMachines = null,
    List<AnomalyFindingDto>? Anomalies = null);

public class AnalyticsService(FormOcrDbContext db, FieldDiscoveryService discovery)
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly Regex GenericTextRegex = new(@"^Text\s+\d+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CsvRowSuffixRegex = new(@"^(?<base>.+?)\s*\(row\s+(?<row>\d+)\)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DowntimeRegex = new(
        @"^(?<num>-?\d+(?:\.\d+)?)\s*(?<unit>h|hr|hrs|hour|hours|m|min|mins|minute|minutes|s|sec|secs|second|seconds)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> MachineKeys = new(StringComparer.OrdinalIgnoreCase)
        { "machine", "machine id", "machine no", "machine number", "equipment", "equipment id", "asset", "asset code", "asset id" };
    private static readonly HashSet<string> DateKeys = new(StringComparer.OrdinalIgnoreCase)
        { "date", "inspection date", "breakdown date", "log date", "event date", "failure date", "record date" };
    private static readonly HashSet<string> FailureKeys = new(StringComparer.OrdinalIgnoreCase)
        { "breakdown reason", "failure reason", "failure type", "failure mode", "fault code", "fault", "defect", "issue", "problem", "breakdown cause", "root cause" };
    private static readonly HashSet<string> DowntimeKeys = new(StringComparer.OrdinalIgnoreCase)
        { "downtime", "down time", "downtime minutes", "downtime mins", "downtime hours", "outage duration", "repair duration" };
    private static readonly HashSet<string> DepartmentKeys = new(StringComparer.OrdinalIgnoreCase)
        { "department", "dept", "area", "plant zone", "zone", "section", "shop" };
    private static readonly HashSet<string> ShiftKeys = new(StringComparer.OrdinalIgnoreCase)
        { "shift", "work shift" };
    private static readonly HashSet<string> StatusKeys = new(StringComparer.OrdinalIgnoreCase)
        { "status", "event type", "record type", "machine status", "outcome" };
    private static readonly HashSet<string> BreakdownStatusValues = new(StringComparer.OrdinalIgnoreCase)
        { "breakdown", "down", "failed", "failure", "fault", "trip", "outage", "stopped" };

    public async Task<AnalyticsResponseDto> AnalyzeAsync(AnalyticsFilterRequest filter, CancellationToken ct = default) =>
        (await AnalyzeDetailedAsync(filter, ct)).Analytics;

    public async Task<ReportDatasetDto> AnalyzeDetailedAsync(AnalyticsFilterRequest filter, CancellationToken ct = default)
    {
        await discovery.SyncAsync(ct);

        var variables = await db.DiscoveredVariables.AsNoTracking().OrderBy(v => v.OriginalName).ToListAsync(ct);
        var rules = await db.IntegrationFieldRules.AsNoTracking().ToListAsync(ct);
        var varByKey = variables.ToDictionary(v => v.NormalizedKey, StringComparer.Ordinal);
        var ruleByVarId = rules.ToDictionary(r => r.VariableId);

        var integratedLogs = await db.IntegrationLogs.AsNoTracking()
            .Where(l => l.Status == "integrated")
            .OrderBy(l => l.AttemptedAt)
            .ThenBy(l => l.Id)
            .ToListAsync(ct);

        var allForms = await db.FormRecords.AsNoTracking()
            .OrderBy(r => r.ProcessedAt)
            .ThenBy(r => r.Id)
            .ToListAsync(ct);

        string requestedScope = (filter.Scope ?? "").Trim().ToLowerInvariant();
        string activeScope = requestedScope switch
        {
            "integrated" => "integrated",
            "verified" => "verified",
            _ => integratedLogs.Count > 0 ? "integrated" : "verified"
        };

        string scopeNotice;
        if (activeScope == "integrated")
        {
            scopeNotice = integratedLogs.Count > 0
                ? $"Analyzing {integratedLogs.Count} integrated record(s) from IntegrationLogs (deduplicated)."
                : "No records have been integrated into an external target dataset yet (0 integrated logs). Switch scope to 'All Verified Forms' or configure an integration target.";
        }
        else
        {
            scopeNotice = integratedLogs.Count == 0
                ? $"No integrated records exist yet (no external target dataset configured). Analyzing {allForms.Count} verified archived form(s) from SQLite (deduplicated)."
                : $"Analyzing all {allForms.Count} verified forms from SQLite (including {integratedLogs.Count} integrated form(s), deduplicated).";
        }

        // Load raw rows + deduplicate by FormId and PayloadHash so nothing is counted twice.
        var rawSources = LoadRawSources(activeScope, integratedLogs, allForms);
        var (dedupedRows, duplicateFormIds) = ExpandAndDeduplicate(rawSources, varByKey, ruleByVarId);

        // Build global filter options strictly from actual deduplicated records.
        var filterOptions = BuildFilterOptions(dedupedRows);

        // Apply user filters.
        var filtered = ApplyFilters(dedupedRows, filter);

        var notices = new List<string>();
        if (filtered.Count == 0)
        {
            notices.Add(rawSources.Count == 0
                ? "No records exist in the selected data scope."
                : "No records match the currently selected filters.");
        }

        var machineBreakdown = BuildMachineBreakdown(filtered);
        var failureDistribution = BuildFailureDistribution(filtered);

        int validDates = filtered.Count(r => r.EventDate.HasValue);
        int invalidOrMissingDates = filtered.Count - validDates;
        var monthly = BuildTrends(filtered, r => r.EventDate!.Value.ToString("yyyy-MM", CultureInfo.InvariantCulture));
        var quarterly = BuildTrends(filtered, r => $"{r.EventDate!.Value.Year}-Q{(r.EventDate!.Value.Month - 1) / 3 + 1}");
        var yearly = BuildTrends(filtered, r => r.EventDate!.Value.Year.ToString(CultureInfo.InvariantCulture));

        int breakdownTotal = filtered.Count(r => r.IsBreakdown);
        var validDowntimes = filtered.Where(r => r.DowntimeMinutes.HasValue).ToList();
        int missingDowntimeCount = filtered.Count - validDowntimes.Count;
        double totalDowntime = validDowntimes.Sum(r => r.DowntimeMinutes!.Value);
        double? avgDowntime = validDowntimes.Count > 0 ? Math.Round(totalDowntime / validDowntimes.Count, 2) : null;

        bool hasBreakdownData = breakdownTotal > 0 || filtered.Any(r => r.HasFailureField || r.HasDowntimeField);
        bool hasDowntimeData = validDowntimes.Count > 0;

        if (filtered.Count > 0 && !hasBreakdownData)
            notices.Add("No breakdown or failure fields (e.g., Breakdown Reason, Fault Code, Failure Type, Downtime) were present in these records; breakdown counts are not inferred from non-failure logs.");
        if (filtered.Count > 0 && !hasDowntimeData)
            notices.Add("No valid downtime duration values were present in these records.");
        if (invalidOrMissingDates > 0)
            notices.Add($"{invalidOrMissingDates} record(s) had missing or unparseable extracted dates and were excluded from time-trend and historical-vs-current date comparisons.");
        if (duplicateFormIds.Count > 0)
            notices.Add($"{duplicateFormIds.Count} duplicate form(s) (#{string.Join(", #", duplicateFormIds)}) were excluded to prevent double counting.");

        var comparison = BuildHistoricalComparison(filtered);
        var numericSummaries = BuildNumericSummaries(filtered, varByKey);
        var seasonalTrends = BuildSeasonalTrends(filtered);
        var recurringMachines = BuildRecurringMachines(filtered);
        var anomalies = BuildAnomalies(filtered, varByKey);

        var summary = new AnalyticsSummaryDto(
            TotalRecordsAnalysed: filtered.Count,
            TotalFormsAnalysed: filtered.Select(r => r.FormId).Distinct().Count(),
            TotalBreakdowns: breakdownTotal,
            HasBreakdownData: hasBreakdownData,
            TotalDowntimeMinutes: Math.Round(totalDowntime, 2),
            HasDowntimeData: hasDowntimeData,
            AverageDowntimeMinutes: avgDowntime,
            MostAffectedMachine: machineBreakdown.Where(m => m.BreakdownCount > 0).OrderByDescending(m => m.BreakdownCount).FirstOrDefault()?.Machine,
            MostCommonFailure: failureDistribution.FirstOrDefault()?.FailureType);

        var accuracy = new AnalyticsAccuracyDto(
            RawSourceRows: rawSources.Count,
            DeduplicatedRecords: dedupedRows.Count,
            DuplicatesExcluded: duplicateFormIds.Count,
            ExcludedDuplicateFormIds: duplicateFormIds,
            FilteredRecords: filtered.Count,
            RecordsWithValidDate: validDates,
            RecordsExcludedInvalidOrMissingDate: invalidOrMissingDates,
            IdentifiableBreakdowns: breakdownTotal,
            RecordsWithValidDowntime: validDowntimes.Count,
            RecordsWithMissingDowntime: missingDowntimeCount,
            TracedFormIds: filtered.Select(r => r.FormId).Distinct().OrderBy(id => id).ToList());

        var analytics = new AnalyticsResponseDto(
            activeScope,
            scopeNotice,
            integratedLogs.Count,
            allForms.Count,
            summary,
            accuracy,
            filterOptions,
            machineBreakdown,
            failureDistribution,
            monthly,
            quarterly,
            yearly,
            comparison,
            numericSummaries,
            notices,
            seasonalTrends,
            recurringMachines,
            anomalies);

        var detailedRecords = filtered.Select(r => new DetailedRecordDto(
            r.FormId,
            r.FileName,
            r.SourceType,
            r.ProcessedAt,
            r.EventDate,
            r.Machine,
            r.FailureReason,
            r.DowntimeMinutes,
            r.Department,
            r.Shift,
            r.IsBreakdown,
            r.FieldPairs)).ToList();

        var stdVars = variables.Select(v =>
        {
            ruleByVarId.TryGetValue(v.Id, out var r);
            return new IntegrationRuleDto(
                v.Id,
                v.OriginalName,
                v.StandardizedName,
                r?.TargetFieldName,
                v.DataType,
                v.Status,
                r?.IsRequired ?? false,
                r?.ApprovedForIntegration ?? true,
                v.OccurrenceCount,
                v.FormCount);
        }).ToList();

        return new ReportDatasetDto(analytics, detailedRecords, stdVars);
    }

    private static List<RawSourceForm> LoadRawSources(
        string activeScope,
        List<IntegrationLog> integratedLogs,
        List<FormRecord> allForms)
    {
        if (activeScope == "integrated")
        {
            var list = new List<RawSourceForm>();
            foreach (var log in integratedLogs)
            {
                var fields = ExtractFieldsFromSnapshot(log.PayloadSnapshotJson);
                list.Add(new RawSourceForm(log.FormId, log.FileName, log.SourceType, log.IntegratedAt ?? log.AttemptedAt, log.PayloadHash, fields));
            }
            return list;
        }

        return allForms.Select(f =>
        {
            var fields = TryParseFields(f.FieldsJson);
            var hash = IntegrationService.ComputePayloadHash(f.SourceType, fields);
            return new RawSourceForm(f.Id, f.FileName, f.SourceType, f.ProcessedAt, hash, fields);
        }).ToList();
    }

    private static (List<LogicalRecord> Records, List<int> DuplicateFormIds) ExpandAndDeduplicate(
        List<RawSourceForm> sources,
        Dictionary<string, DiscoveredVariable> varByKey,
        Dictionary<int, IntegrationFieldRule> ruleByVarId)
    {
        var records = new List<LogicalRecord>();
        var seenFormIds = new HashSet<int>();
        var seenHashes = new HashSet<string>(StringComparer.Ordinal);
        var dupFormIds = new List<int>();

        foreach (var src in sources)
        {
            if (!seenFormIds.Add(src.FormId))
            {
                dupFormIds.Add(src.FormId);
                continue;
            }

            if (!string.IsNullOrWhiteSpace(src.PayloadHash) && !seenHashes.Add(src.PayloadHash))
            {
                dupFormIds.Add(src.FormId);
                continue;
            }

            // Detect multi-row CSV table fields like "Operator (row 1)" and analyze each row cleanly.
            var rowGroups = new Dictionary<int, List<FormField>>();
            var nonRowFields = new List<FormField>();

            foreach (var f in src.Fields)
            {
                if (f is null || string.IsNullOrWhiteSpace(f.Name)) continue;
                var m = CsvRowSuffixRegex.Match(f.Name.Trim());
                if (m.Success && int.TryParse(m.Groups["row"].Value, out int rowIdx))
                {
                    if (!rowGroups.TryGetValue(rowIdx, out var list))
                    {
                        list = [];
                        rowGroups[rowIdx] = list;
                    }
                    list.Add(new FormField
                    {
                        Name = m.Groups["base"].Value.Trim(),
                        Value = f.Value,
                        Confidence = f.Confidence,
                        Page = f.Page,
                        Labeled = f.Labeled
                    });
                }
                else
                {
                    nonRowFields.Add(f);
                }
            }

            if (rowGroups.Count > 0)
            {
                foreach (var (_, group) in rowGroups.OrderBy(kv => kv.Key))
                {
                    var combined = nonRowFields.Concat(group).ToList();
                    records.Add(BuildLogicalRecord(src, combined, varByKey, ruleByVarId));
                }
            }
            else if (nonRowFields.Count > 0)
            {
                records.Add(BuildLogicalRecord(src, nonRowFields, varByKey, ruleByVarId));
            }
        }

        return (records, dupFormIds);
    }

    private static LogicalRecord BuildLogicalRecord(
        RawSourceForm src,
        List<FormField> fields,
        Dictionary<string, DiscoveredVariable> varByKey,
        Dictionary<int, IntegrationFieldRule> ruleByVarId)
    {
        var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var fieldPairs = new List<DetailedFieldPairDto>();
        string? machine = null, failure = null, department = null, shift = null, statusVal = null;
        DateTime? eventDate = null;
        double? downtimeMins = null;
        bool isGenericOnly;
        bool hasFailureField = false, hasDowntimeField = false;

        foreach (var field in fields)
        {
            var rawName = field.Name.Trim();
            isGenericOnly = !field.Labeled && GenericTextRegex.IsMatch(rawName);
            var clean = FieldDiscoveryService.CleanVariableName(rawName);
            var key = FieldDiscoveryService.NormalizeKey(clean);
            var val = (field.Value ?? "").Trim();

            string canonicalName = clean;
            string dataType = "string";
            if (!isGenericOnly && varByKey.TryGetValue(key, out var v))
            {
                ruleByVarId.TryGetValue(v.Id, out var rule);
                dataType = v.DataType;
                if (!string.IsNullOrWhiteSpace(rule?.TargetFieldName))
                    canonicalName = rule!.TargetFieldName!.Trim();
                else if (!string.IsNullOrWhiteSpace(v.StandardizedName))
                    canonicalName = v.StandardizedName!.Trim();
                else
                    canonicalName = v.OriginalName;
            }

            fieldPairs.Add(new DetailedFieldPairDto(
                rawName,
                isGenericOnly ? rawName : canonicalName,
                val,
                dataType,
                field.Confidence,
                field.Page > 0 ? field.Page : 1,
                field.Labeled));

            if (isGenericOnly)
                continue;

            if (!string.IsNullOrEmpty(val))
                resolved.TryAdd(canonicalName, val);

            if (machine is null && IsRole(clean, canonicalName, MachineKeys) && !string.IsNullOrEmpty(val))
                machine = val;

            if (eventDate is null && IsRole(clean, canonicalName, DateKeys) && !string.IsNullOrEmpty(val))
            {
                if (TryParseDate(val, out var dt))
                    eventDate = dt;
            }

            if (IsRole(clean, canonicalName, FailureKeys))
            {
                hasFailureField = true;
                if (failure is null && !IsMissingPlaceholder(val))
                    failure = val;
            }

            if (IsRole(clean, canonicalName, DowntimeKeys))
            {
                hasDowntimeField = true;
                if (downtimeMins is null && TryParseDowntimeMinutes(val, out var mins))
                    downtimeMins = mins;
            }

            if (department is null && IsRole(clean, canonicalName, DepartmentKeys) && !string.IsNullOrEmpty(val))
                department = val;

            if (shift is null && IsRole(clean, canonicalName, ShiftKeys) && !string.IsNullOrEmpty(val))
                shift = val;

            if (statusVal is null && IsRole(clean, canonicalName, StatusKeys) && !string.IsNullOrEmpty(val))
                statusVal = val;
        }

        // Do NOT assume every record is a breakdown: require explicit failure reason, positive downtime, or breakdown status.
        bool isBreakdown = !string.IsNullOrWhiteSpace(failure)
            || (downtimeMins.HasValue && downtimeMins.Value > 0)
            || (!string.IsNullOrWhiteSpace(statusVal) && BreakdownStatusValues.Contains(statusVal));

        return new LogicalRecord(
            src.FormId,
            src.FileName,
            src.SourceType,
            src.ProcessedAt,
            machine,
            eventDate,
            failure,
            downtimeMins,
            department,
            shift,
            isBreakdown,
            hasFailureField,
            hasDowntimeField,
            resolved,
            fieldPairs);
    }

    private static bool IsRole(string cleanName, string canonicalName, HashSet<string> keys) =>
        keys.Contains(cleanName) || keys.Contains(canonicalName);

    private static bool IsMissingPlaceholder(string val) =>
        string.IsNullOrWhiteSpace(val) || val is "-" or "—" or "N/A" or "NA" or "none" or "None" or "nil";

    public static bool TryParseDate(string value, out DateTime parsed)
    {
        parsed = default;
        if (IsMissingPlaceholder(value) || value.All(char.IsDigit))
            return false;

        string[] formats =
        [
            "dd/MM/yyyy", "d/M/yyyy", "dd-MM-yyyy", "d-M-yyyy",
            "yyyy-MM-dd", "yyyy/MM/dd", "MM/dd/yyyy", "M/d/yyyy",
            "dd MMM yyyy", "d MMM yyyy", "MMMM d, yyyy"
        ];
        if (DateTime.TryParseExact(value.Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
            return true;

        return DateTime.TryParse(value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed);
    }

    public static bool TryParseDowntimeMinutes(string value, out double minutes)
    {
        minutes = 0;
        if (IsMissingPlaceholder(value)) return false;

        var m = DowntimeRegex.Match(value.Trim());
        if (!m.Success) return false;
        if (!double.TryParse(m.Groups["num"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double raw))
            return false;
        if (raw < 0) return false;

        var unit = m.Groups["unit"].Value.ToLowerInvariant();
        minutes = unit switch
        {
            "h" or "hr" or "hrs" or "hour" or "hours" => Math.Round(raw * 60.0, 2),
            "s" or "sec" or "secs" or "second" or "seconds" => Math.Round(raw / 60.0, 2),
            _ => Math.Round(raw, 2)
        };
        return true;
    }

    private static AnalyticsFilterOptionsDto BuildFilterOptions(List<LogicalRecord> rows) => new(
        Machines: rows.Where(r => r.Machine is not null).Select(r => r.Machine!).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList(),
        FailureTypes: rows.Where(r => r.FailureReason is not null).Select(r => r.FailureReason!).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList(),
        Departments: rows.Where(r => r.Department is not null).Select(r => r.Department!).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList(),
        Shifts: rows.Where(r => r.Shift is not null).Select(r => r.Shift!).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList(),
        AvailableVariables: rows.SelectMany(r => r.Fields.Keys).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList());

    private static List<LogicalRecord> ApplyFilters(List<LogicalRecord> rows, AnalyticsFilterRequest f) =>
        rows.Where(r =>
        {
            if (!string.IsNullOrWhiteSpace(f.Machine) && !string.Equals(r.Machine, f.Machine.Trim(), StringComparison.OrdinalIgnoreCase))
                return false;
            if (!string.IsNullOrWhiteSpace(f.FailureType) && !string.Equals(r.FailureReason, f.FailureType.Trim(), StringComparison.OrdinalIgnoreCase))
                return false;
            if (!string.IsNullOrWhiteSpace(f.Department) && !string.Equals(r.Department, f.Department.Trim(), StringComparison.OrdinalIgnoreCase))
                return false;
            if (!string.IsNullOrWhiteSpace(f.Shift) && !string.Equals(r.Shift, f.Shift.Trim(), StringComparison.OrdinalIgnoreCase))
                return false;
            if (f.DateFrom.HasValue && (!r.EventDate.HasValue || r.EventDate.Value.Date < f.DateFrom.Value.Date))
                return false;
            if (f.DateTo.HasValue && (!r.EventDate.HasValue || r.EventDate.Value.Date > f.DateTo.Value.Date))
                return false;
            if (!string.IsNullOrWhiteSpace(f.CustomField) && !string.IsNullOrWhiteSpace(f.CustomValue))
            {
                if (!r.Fields.TryGetValue(f.CustomField.Trim(), out var v)
                    || !v.Contains(f.CustomValue.Trim(), StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }).ToList();

    private static List<MachineAnalyticsDto> BuildMachineBreakdown(List<LogicalRecord> rows) =>
        rows.Where(r => !string.IsNullOrWhiteSpace(r.Machine))
            .GroupBy(r => r.Machine!, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var breakdowns = g.Count(r => r.IsBreakdown);
                var validDt = g.Where(r => r.DowntimeMinutes.HasValue).ToList();
                var missingDt = g.Count() - validDt.Count;
                double totalDt = Math.Round(validDt.Sum(r => r.DowntimeMinutes!.Value), 2);
                double? avgDt = breakdowns > 0 && validDt.Count > 0
                    ? Math.Round(totalDt / breakdowns, 2)
                    : validDt.Count > 0 ? Math.Round(totalDt / validDt.Count, 2) : null;

                return new MachineAnalyticsDto(
                    g.First().Machine!,
                    g.Count(),
                    breakdowns,
                    validDt.Count,
                    missingDt,
                    totalDt,
                    avgDt,
                    g.Select(r => r.FormId).Distinct().OrderBy(id => id).ToList());
            })
            .OrderByDescending(m => m.BreakdownCount)
            .ThenByDescending(m => m.TotalDowntimeMinutes)
            .ThenByDescending(m => m.TotalRecords)
            .ThenBy(m => m.Machine)
            .ToList();

    private static List<FailureAnalyticsDto> BuildFailureDistribution(List<LogicalRecord> rows) =>
        rows.Where(r => !string.IsNullOrWhiteSpace(r.FailureReason))
            .GroupBy(r => r.FailureReason!, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var dtList = g.Where(r => r.DowntimeMinutes.HasValue).Select(r => r.DowntimeMinutes!.Value).ToList();
                double? totalDt = dtList.Count > 0 ? Math.Round(dtList.Sum(), 2) : null;
                return new FailureAnalyticsDto(
                    g.First().FailureReason!,
                    g.Count(),
                    g.Count() > 1,
                    totalDt,
                    g.Where(r => r.Machine is not null).Select(r => r.Machine!).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList(),
                    g.Select(r => r.FormId).Distinct().OrderBy(id => id).ToList());
            })
            .OrderByDescending(f => f.Count)
            .ThenBy(f => f.FailureType)
            .ToList();

    private static List<TimeTrendPointDto> BuildTrends(List<LogicalRecord> rows, Func<LogicalRecord, string> periodSelector) =>
        rows.Where(r => r.EventDate.HasValue)
            .GroupBy(periodSelector)
            .OrderBy(g => g.Key)
            .Select(g => new TimeTrendPointDto(
                g.Key,
                g.Count(),
                g.Count(r => r.IsBreakdown),
                Math.Round(g.Where(r => r.DowntimeMinutes.HasValue).Sum(r => r.DowntimeMinutes!.Value), 2),
                g.Count(r => r.DowntimeMinutes.HasValue),
                g.Select(r => r.FormId).Distinct().OrderBy(id => id).ToList()))
            .ToList();

    private static HistoricalComparisonDto BuildHistoricalComparison(List<LogicalRecord> rows)
    {
        int cutoffYear = DateTime.UtcNow.Year - 1; // e.g., < 2025 historical legacy vs >= 2025 current
        var dated = rows.Where(r => r.EventDate.HasValue).ToList();

        var histRows = dated.Where(r => r.EventDate!.Value.Year < cutoffYear).ToList();
        var currRows = dated.Where(r => r.EventDate!.Value.Year >= cutoffYear).ToList();

        EraMetricsDto BuildEra(string label, List<LogicalRecord> list)
        {
            var dt = list.Where(r => r.DowntimeMinutes.HasValue).ToList();
            int bCount = list.Count(r => r.IsBreakdown);
            double totalDt = Math.Round(dt.Sum(r => r.DowntimeMinutes!.Value), 2);
            return new EraMetricsDto(
                label,
                list.Count,
                bCount,
                dt.Count,
                totalDt,
                dt.Count > 0 ? Math.Round(totalDt / dt.Count, 2) : null,
                list.Where(r => r.Machine is not null).GroupBy(r => r.Machine!, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).Take(5).Select(g => g.First().Machine!).ToList(),
                list.Where(r => r.FailureReason is not null).GroupBy(r => r.FailureReason!, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).Take(5).Select(g => g.First().FailureReason!).ToList());
        }

        var histEra = BuildEra($"Historical (< {cutoffYear})", histRows);
        var currEra = BuildEra($"Current (>= {cutoffYear})", currRows);

        var recurringMachines = histRows
            .Where(r => r.Machine is not null && (r.IsBreakdown || currRows.Any(c => string.Equals(c.Machine, r.Machine, StringComparison.OrdinalIgnoreCase))))
            .Select(r => r.Machine!)
            .Intersect(currRows.Where(r => r.Machine is not null).Select(r => r.Machine!), StringComparer.OrdinalIgnoreCase)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x)
            .ToList();

        var sharedFailures = histRows
            .Where(r => r.FailureReason is not null)
            .Select(r => r.FailureReason!)
            .Intersect(currRows.Where(r => r.FailureReason is not null).Select(r => r.FailureReason!), StringComparer.OrdinalIgnoreCase)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x)
            .ToList();

        if (histRows.Count == 0 || currRows.Count == 0)
        {
            return new HistoricalComparisonDto(
                false,
                $"Insufficient dated records in both eras for comparison ({histRows.Count} historical < {cutoffYear}, {currRows.Count} current >= {cutoffYear}).",
                cutoffYear, histEra, currEra, null, null, recurringMachines, sharedFailures);
        }

        bool bothHaveBreakdowns = histEra.BreakdownCount > 0 || currEra.BreakdownCount > 0;
        bool bothHaveDowntime = histEra.ValidDowntimeCount > 0 && currEra.ValidDowntimeCount > 0;

        if (!bothHaveBreakdowns && !bothHaveDowntime)
        {
            return new HistoricalComparisonDto(
                false,
                $"Both eras have dated records ({histRows.Count} historical, {currRows.Count} current), but neither contains compatible breakdown or downtime fields to compare.",
                cutoffYear, histEra, currEra, null, null, recurringMachines, sharedFailures);
        }

        double? bdDelta = histEra.BreakdownCount > 0
            ? Math.Round(((double)(currEra.BreakdownCount - histEra.BreakdownCount) / histEra.BreakdownCount) * 100.0, 1)
            : null;
        double? dtDelta = bothHaveDowntime && histEra.TotalDowntimeMinutes > 0
            ? Math.Round(((currEra.TotalDowntimeMinutes - histEra.TotalDowntimeMinutes) / histEra.TotalDowntimeMinutes) * 100.0, 1)
            : null;

        return new HistoricalComparisonDto(
            true,
            $"Comparing {histRows.Count} historical record(s) (< {cutoffYear}) against {currRows.Count} current record(s) (>= {cutoffYear}).",
            cutoffYear, histEra, currEra, bdDelta, dtDelta, recurringMachines, sharedFailures);
    }

    private static List<DynamicNumericSummaryDto> BuildNumericSummaries(
        List<LogicalRecord> rows,
        Dictionary<string, DiscoveredVariable> varByKey)
    {
        var numericByVar = new Dictionary<string, (List<double> Vals, int Missing, HashSet<int> Forms)>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in rows)
        {
            foreach (var (name, rawVal) in row.Fields)
            {
                var key = FieldDiscoveryService.NormalizeKey(name);
                bool looksNumericVar = varByKey.TryGetValue(key, out var dv) && dv.DataType == "number";
                bool parsed = double.TryParse(rawVal, NumberStyles.Float, CultureInfo.InvariantCulture, out double num);
                if (!looksNumericVar && !parsed)
                    continue;

                if (!numericByVar.TryGetValue(name, out var agg))
                {
                    agg = ([], 0, []);
                    numericByVar[name] = agg;
                }

                if (parsed)
                {
                    agg.Vals.Add(num);
                    agg.Forms.Add(row.FormId);
                }
                else
                {
                    agg.Missing++;
                }

                numericByVar[name] = agg;
            }
        }

        return numericByVar
            .Where(kv => kv.Value.Vals.Count > 0)
            .Select(kv => new DynamicNumericSummaryDto(
                kv.Key,
                kv.Value.Vals.Count,
                kv.Value.Missing,
                Math.Round(kv.Value.Vals.Sum(), 2),
                Math.Round(kv.Value.Vals.Average(), 2),
                Math.Round(kv.Value.Vals.Min(), 2),
                Math.Round(kv.Value.Vals.Max(), 2),
                kv.Value.Forms.OrderBy(id => id).ToList()))
            .OrderByDescending(s => s.ValidCount)
            .ThenBy(s => s.VariableName)
            .ToList();
    }

    private static List<SeasonalBreakdownDto> BuildSeasonalTrends(List<LogicalRecord> rows)
    {
        static string SeasonOf(int month) => month switch
        {
            12 or 1 or 2 => "Winter (Dec-Feb)",
            3 or 4 or 5 => "Spring (Mar-May)",
            6 or 7 or 8 => "Summer (Jun-Aug)",
            _ => "Autumn (Sep-Nov)"
        };

        string[] order = ["Winter (Dec-Feb)", "Spring (Mar-May)", "Summer (Jun-Aug)", "Autumn (Sep-Nov)"];
        var orderMap = order.Select((s, i) => (s, i)).ToDictionary(x => x.s, x => x.i);

        return rows.Where(r => r.EventDate.HasValue)
            .GroupBy(r => SeasonOf(r.EventDate!.Value.Month))
            .OrderBy(g => orderMap[g.Key])
            .Select(g => new SeasonalBreakdownDto(
                g.Key,
                g.Count(),
                g.Count(r => r.IsBreakdown),
                Math.Round(g.Where(r => r.DowntimeMinutes.HasValue).Sum(r => r.DowntimeMinutes!.Value), 2),
                g.Count(r => r.DowntimeMinutes.HasValue),
                g.Where(r => r.Machine is not null).Select(r => r.Machine!).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList(),
                g.Select(r => r.FormId).Distinct().OrderBy(id => id).ToList()))
            .ToList();
    }

    private static List<RecurringMachineDto> BuildRecurringMachines(List<LogicalRecord> rows) =>
        rows.Where(r => !string.IsNullOrWhiteSpace(r.Machine) && r.IsBreakdown)
            .GroupBy(r => r.Machine!, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() >= 2)
            .Select(g => new RecurringMachineDto(
                g.First().Machine!,
                g.Count(),
                Math.Round(g.Where(r => r.DowntimeMinutes.HasValue).Sum(r => r.DowntimeMinutes!.Value), 2),
                g.Where(r => !string.IsNullOrWhiteSpace(r.FailureReason))
                    .GroupBy(r => r.FailureReason!, StringComparer.OrdinalIgnoreCase)
                    .Where(fg => fg.Count() >= 2)
                    .Select(fg => $"{fg.First().FailureReason} ({fg.Count()}x)")
                    .ToList(),
                g.Select(r => r.FormId).Distinct().OrderBy(id => id).ToList()))
            .OrderByDescending(m => m.BreakdownCount)
            .ToList();

    private static List<AnomalyFindingDto> BuildAnomalies(
        List<LogicalRecord> rows,
        Dictionary<string, DiscoveredVariable> varByKey)
    {
        var findings = new List<AnomalyFindingDto>();

        var dtRows = rows.Where(r => r.DowntimeMinutes.HasValue && r.DowntimeMinutes.Value > 0).ToList();
        if (dtRows.Count >= 3)
        {
            double mean = dtRows.Average(r => r.DowntimeMinutes!.Value);
            double variance = dtRows.Average(r => Math.Pow(r.DowntimeMinutes!.Value - mean, 2));
            double std = Math.Sqrt(variance);
            if (std > 0)
            {
                foreach (var r in dtRows)
                {
                    double z = (r.DowntimeMinutes!.Value - mean) / std;
                    if (z >= 1.8)
                    {
                        findings.Add(new AnomalyFindingDto(
                            "Downtime (min)",
                            r.Machine ?? $"Form #{r.FormId}",
                            r.DowntimeMinutes.Value,
                            Math.Round(mean, 2),
                            Math.Round(z, 2),
                            $"Downtime {r.DowntimeMinutes.Value} min is {z:F1}x std-dev above mean ({mean:F1} min).",
                            r.FormId,
                            r.FileName));
                    }
                }
            }
        }

        // Also check numeric variables (e.g., Scrap or Bearing Vibration) when >= 3 observations exist.
        var numVars = new Dictionary<string, List<(LogicalRecord Row, double Val)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rows)
        {
            foreach (var (name, rawVal) in r.Fields)
            {
                var key = FieldDiscoveryService.NormalizeKey(name);
                if (IsRole(name, name, DowntimeKeys)) continue;
                bool isNumVar = varByKey.TryGetValue(key, out var dv) && dv.DataType == "number";
                if (!isNumVar && !double.TryParse(rawVal, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                    continue;
                if (!double.TryParse(rawVal, NumberStyles.Float, CultureInfo.InvariantCulture, out double val))
                    continue;

                if (!numVars.TryGetValue(name, out var list))
                {
                    list = [];
                    numVars[name] = list;
                }
                list.Add((r, val));
            }
        }

        foreach (var (varName, items) in numVars)
        {
            if (items.Count < 3) continue;
            double mean = items.Average(x => x.Val);
            double std = Math.Sqrt(items.Average(x => Math.Pow(x.Val - mean, 2)));
            if (std <= 0) continue;

            foreach (var (row, val) in items)
            {
                double z = (val - mean) / std;
                if (z >= 1.8)
                {
                    findings.Add(new AnomalyFindingDto(
                        varName,
                        row.Machine ?? $"Form #{row.FormId}",
                        val,
                        Math.Round(mean, 2),
                        Math.Round(z, 2),
                        $"{varName}={val} exceeds baseline mean ({mean:F2}) by {z:F1} std-dev.",
                        row.FormId,
                        row.FileName));
                }
            }
        }

        return findings.OrderByDescending(f => f.ZScore).ToList();
    }

    private static List<FormField> ExtractFieldsFromSnapshot(string? snapshotJson)
    {
        if (string.IsNullOrWhiteSpace(snapshotJson)) return [];
        try
        {
            var payload = JsonSerializer.Deserialize<IntegrationRecordPayload>(snapshotJson, JsonOpts);
            if (payload is null) return [];

            var list = new List<FormField>();
            foreach (var m in payload.MappedFields)
            {
                list.Add(new FormField
                {
                    Name = m.TargetName,
                    Value = m.Value,
                    Confidence = m.Confidence,
                    Page = m.Page,
                    Labeled = true
                });
            }
            foreach (var u in payload.UnmappedFields)
            {
                list.Add(new FormField
                {
                    Name = u.OriginalName,
                    Value = u.Value,
                    Confidence = u.Confidence,
                    Page = u.Page,
                    Labeled = u.Labeled
                });
            }
            return list;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static List<FormField> TryParseFields(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<FormField>>(json, JsonOpts) ?? []; }
        catch (JsonException) { return []; }
    }

    private sealed record RawSourceForm(
        int FormId,
        string FileName,
        string SourceType,
        DateTime ProcessedAt,
        string PayloadHash,
        List<FormField> Fields);

    private sealed record LogicalRecord(
        int FormId,
        string FileName,
        string SourceType,
        DateTime ProcessedAt,
        string? Machine,
        DateTime? EventDate,
        string? FailureReason,
        double? DowntimeMinutes,
        string? Department,
        string? Shift,
        bool IsBreakdown,
        bool HasFailureField,
        bool HasDowntimeField,
        Dictionary<string, string> Fields,
        List<DetailedFieldPairDto> FieldPairs);
}
