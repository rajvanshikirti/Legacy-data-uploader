using System.Globalization;
using System.Security;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using FormOCR.Api.Data;
using Microsoft.EntityFrameworkCore;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace FormOCR.Api.Services;

public record ReportBuildRequest(
    string? ReportName = null,
    string? ReportType = null,
    string? Format = null,
    string? Scope = null,
    string? Machine = null,
    DateTime? DateFrom = null,
    DateTime? DateTo = null,
    string? FailureType = null,
    string? Department = null,
    string? Shift = null,
    string? CustomField = null,
    string? CustomValue = null,
    List<string>? Sections = null,
    string? CsvTarget = null);

public record ReportSectionStatusDto(
    string Key,
    string Title,
    bool Requested,
    bool HasSufficientData,
    string StatusNote);

public record ReportPreviewDto(
    string ReportName,
    string ReportType,
    string Format,
    string ActiveScope,
    string ScopeNotice,
    DateTime GeneratedPreviewAt,
    Dictionary<string, string> AppliedFilters,
    AnalyticsFilterOptionsDto AvailableFilters,
    AnalyticsSummaryDto Summary,
    AnalyticsAccuracyDto Accuracy,
    List<ReportSectionStatusDto> Sections,
    List<string> KeyFindings,
    List<string> Limitations,
    List<DetailedRecordDto> SampleRecords);

public record ReportHistoryItemDto(
    int Id,
    string ReportName,
    string ReportType,
    string Format,
    string Status,
    Dictionary<string, string> AppliedFilters,
    List<string> IncludedSections,
    int RecordCount,
    long FileSizeBytes,
    string? ErrorMessage,
    DateTime GeneratedAt,
    bool FileAvailable);

public record GeneratedReportResponseDto(
    ReportHistoryItemDto Report,
    string DownloadUrl);

public class ReportService(
    FormOcrDbContext db,
    AnalyticsService analytics,
    IHostEnvironment env)
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private static readonly (string Key, string Title)[] AllSections =
    [
        ("records", "All / Filtered Manufacturing Records"),
        ("machines", "Machine-Wise Breakdown Analysis"),
        ("downtime", "Downtime Analysis"),
        ("failures", "Failure Reason Analysis"),
        ("monthly", "Monthly Manufacturing Trends"),
        ("yearly", "Yearly Manufacturing Trends"),
        ("seasonal", "Seasonal Breakdown Analysis"),
        ("recurring", "Recurring Machine Problems"),
        ("anomalies", "Anomaly Detection Results"),
        ("comparison", "Historical vs Current Comparison")
    ];

    private static readonly HashSet<string> AllowedFormats = new(StringComparer.OrdinalIgnoreCase) { "pdf", "xlsx", "csv" };

    static ReportService()
    {
        QuestPDF.Settings.License = LicenseType.Community;
    }

    public async Task<ReportPreviewDto> PreviewAsync(ReportBuildRequest req, CancellationToken ct = default)
    {
        var norm = NormalizeAndValidate(req);
        var dataset = await analytics.AnalyzeDetailedAsync(ToFilter(norm), ct);
        return BuildPreview(norm, dataset);
    }

    public async Task<GeneratedReportResponseDto> GenerateAsync(ReportBuildRequest req, CancellationToken ct = default)
    {
        var norm = NormalizeAndValidate(req);
        var dataset = await analytics.AnalyzeDetailedAsync(ToFilter(norm), ct);
        var preview = BuildPreview(norm, dataset);
        var includedKeys = preview.Sections.Where(s => s.Requested && s.HasSufficientData).Select(s => s.Key).ToList();

        var now = DateTime.UtcNow;
        var record = new ReportRecord
        {
            ReportName = preview.ReportName,
            ReportType = norm.ReportType,
            Format = norm.Format,
            Status = "completed",
            AppliedFiltersJson = JsonSerializer.Serialize(preview.AppliedFilters),
            IncludedSectionsJson = JsonSerializer.Serialize(includedKeys),
            RecordCount = dataset.Records.Count,
            GeneratedAt = now
        };

        try
        {
            byte[] bytes = norm.Format switch
            {
                "pdf" => RenderPdf(preview, dataset, includedKeys),
                "xlsx" => RenderExcel(preview, dataset, includedKeys),
                "csv" => RenderCsv(norm.CsvTarget, dataset),
                _ => throw new ArgumentException($"Unsupported format '{norm.Format}'.")
            };

            var reportsDir = Path.Combine(env.ContentRootPath, "reports");
            Directory.CreateDirectory(reportsDir);

            db.ReportRecords.Add(record);
            await db.SaveChangesAsync(ct);

            var safeSlug = new string(preview.ReportName
                .Select(c => char.IsLetterOrDigit(c) ? c : '_')
                .ToArray()).Trim('_');
            if (safeSlug.Length > 40) safeSlug = safeSlug[..40];
            if (string.IsNullOrWhiteSpace(safeSlug)) safeSlug = "report";

            var fileName = $"report_{record.Id}_{safeSlug}_{now:yyyyMMdd_HHmmss}.{norm.Format}";
            var relPath = Path.Combine("reports", fileName);
            var fullPath = Path.Combine(env.ContentRootPath, relPath);
            await File.WriteAllBytesAsync(fullPath, bytes, ct);

            record.FilePath = relPath;
            record.FileSizeBytes = bytes.LongLength;
            await db.SaveChangesAsync(ct);

            return new GeneratedReportResponseDto(ToHistoryDto(record), $"/api/reports/history/{record.Id}/download");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            record.Status = "failed";
            record.ErrorMessage = ex.Message;
            if (record.Id == 0) db.ReportRecords.Add(record);
            await db.SaveChangesAsync(ct);
            throw;
        }
    }

    public async Task<List<ReportHistoryItemDto>> GetHistoryAsync(CancellationToken ct = default)
    {
        var items = await db.ReportRecords.AsNoTracking()
            .OrderByDescending(r => r.GeneratedAt)
            .ThenByDescending(r => r.Id)
            .ToListAsync(ct);
        return items.Select(ToHistoryDto).ToList();
    }

    public async Task<(byte[] Bytes, string ContentType, string DownloadName)?> GetDownloadAsync(int id, CancellationToken ct = default)
    {
        var r = await db.ReportRecords.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (r is null || string.IsNullOrWhiteSpace(r.FilePath)) return null;

        var full = Path.Combine(env.ContentRootPath, r.FilePath);
        if (!File.Exists(full)) return null;

        var bytes = await File.ReadAllBytesAsync(full, ct);
        var ctType = r.Format.ToLowerInvariant() switch
        {
            "pdf" => "application/pdf",
            "xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            _ => "text/csv; charset=utf-8"
        };
        var name = Path.GetFileName(full);
        return (bytes, ctType, name);
    }

    public async Task<bool> DeleteAsync(int id, CancellationToken ct = default)
    {
        var r = await db.ReportRecords.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (r is null) return false;

        if (!string.IsNullOrWhiteSpace(r.FilePath))
        {
            var full = Path.Combine(env.ContentRootPath, r.FilePath);
            if (File.Exists(full)) File.Delete(full);
        }

        db.ReportRecords.Remove(r);
        await db.SaveChangesAsync(ct);
        return true;
    }

    private ReportHistoryItemDto ToHistoryDto(ReportRecord r)
    {
        bool exists = !string.IsNullOrWhiteSpace(r.FilePath)
            && File.Exists(Path.Combine(env.ContentRootPath, r.FilePath));
        return new ReportHistoryItemDto(
            r.Id,
            r.ReportName,
            r.ReportType,
            r.Format,
            r.Status,
            Deserialize<Dictionary<string, string>>(r.AppliedFiltersJson) ?? [],
            Deserialize<List<string>>(r.IncludedSectionsJson) ?? [],
            r.RecordCount,
            r.FileSizeBytes,
            r.ErrorMessage,
            r.GeneratedAt,
            exists);
    }

    private static NormalizedReportRequest NormalizeAndValidate(ReportBuildRequest req)
    {
        var format = (req.Format ?? "pdf").Trim().ToLowerInvariant();
        if (!AllowedFormats.Contains(format))
            throw new ArgumentException("Export format must be 'pdf', 'xlsx', or 'csv'.");

        if (req.DateFrom.HasValue && req.DateTo.HasValue && req.DateFrom.Value.Date > req.DateTo.Value.Date)
            throw new ArgumentException("'Date From' cannot be later than 'Date To'.");

        var reportType = string.IsNullOrWhiteSpace(req.ReportType) ? "comprehensive" : req.ReportType.Trim().ToLowerInvariant();
        var csvTarget = string.IsNullOrWhiteSpace(req.CsvTarget) ? MapDefaultCsvTarget(reportType) : req.CsvTarget.Trim().ToLowerInvariant();

        var requestedSections = req.Sections is { Count: > 0 }
            ? req.Sections.Select(s => s.Trim().ToLowerInvariant()).Distinct().ToList()
            : DefaultSectionsForType(reportType);

        var defaultName = reportType switch
        {
            "all_records" => "All Manufacturing Records Report",
            "machine_breakdown" => "Machine-Wise Breakdown Report",
            "downtime" => "Downtime Analysis Report",
            "failure_reasons" => "Failure Reason Analysis Report",
            "monthly_trends" => "Monthly Manufacturing Trends",
            "yearly_trends" => "Yearly Manufacturing Trends",
            "seasonal_analysis" => "Seasonal Breakdown Analysis",
            "recurring_problems" => "Recurring Machine Problems Report",
            "anomalies" => "Anomaly Detection Report",
            "historical_vs_current" => "Historical vs Current Comparison",
            _ => "Manufacturing Executive Report"
        };

        var name = string.IsNullOrWhiteSpace(req.ReportName) ? defaultName : req.ReportName.Trim();

        return new NormalizedReportRequest(
            name,
            reportType,
            format,
            csvTarget,
            req.Scope,
            req.Machine,
            req.DateFrom,
            req.DateTo,
            req.FailureType,
            req.Department,
            req.Shift,
            req.CustomField,
            req.CustomValue,
            requestedSections);
    }

    private static string MapDefaultCsvTarget(string reportType) => reportType switch
    {
        "machine_breakdown" => "machines",
        "downtime" => "downtime",
        "failure_reasons" => "failures",
        "seasonal_analysis" => "seasonal",
        "monthly_trends" => "monthly",
        "yearly_trends" => "yearly",
        _ => "records"
    };

    private static List<string> DefaultSectionsForType(string reportType) => reportType switch
    {
        "all_records" => ["records"],
        "machine_breakdown" => ["machines", "records"],
        "downtime" => ["downtime", "machines"],
        "failure_reasons" => ["failures", "recurring"],
        "monthly_trends" => ["monthly"],
        "yearly_trends" => ["yearly"],
        "seasonal_analysis" => ["seasonal"],
        "recurring_problems" => ["recurring", "failures"],
        "anomalies" => ["anomalies"],
        "historical_vs_current" => ["comparison"],
        _ => AllSections.Select(s => s.Key).ToList()
    };

    private static AnalyticsFilterRequest ToFilter(NormalizedReportRequest r) =>
        new(r.Scope, r.Machine, r.DateFrom, r.DateTo, r.FailureType, r.Department, r.Shift, r.CustomField, r.CustomValue);

    private static ReportPreviewDto BuildPreview(NormalizedReportRequest req, ReportDatasetDto dataset)
    {
        var a = dataset.Analytics;
        var applied = new Dictionary<string, string> { ["Scope"] = a.ActiveScope };
        if (req.DateFrom.HasValue) applied["DateFrom"] = req.DateFrom.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (req.DateTo.HasValue) applied["DateTo"] = req.DateTo.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(req.Machine)) applied["Machine"] = req.Machine.Trim();
        if (!string.IsNullOrWhiteSpace(req.FailureType)) applied["FailureType"] = req.FailureType.Trim();
        if (!string.IsNullOrWhiteSpace(req.Department)) applied["Department"] = req.Department.Trim();
        if (!string.IsNullOrWhiteSpace(req.Shift)) applied["Shift"] = req.Shift.Trim();
        if (!string.IsNullOrWhiteSpace(req.CustomField) && !string.IsNullOrWhiteSpace(req.CustomValue))
            applied[$"Var:{req.CustomField.Trim()}"] = req.CustomValue.Trim();

        var sectionStatuses = AllSections.Select(s =>
        {
            bool requested = req.RequestedSections.Contains(s.Key);
            var (hasData, note) = EvaluateSectionAvailability(s.Key, dataset);
            return new ReportSectionStatusDto(s.Key, s.Title, requested, hasData, note);
        }).ToList();

        var findings = new List<string>
        {
            $"Analysed {a.Summary.TotalRecordsAnalysed} deduplicated record(s) across {a.Summary.TotalFormsAnalysed} source form(s)."
        };
        if (a.Summary.HasBreakdownData)
            findings.Add($"Identified {a.Summary.TotalBreakdowns} breakdown event(s); top affected machine: {a.Summary.MostAffectedMachine ?? "N/A"}.");
        if (a.Summary.HasDowntimeData)
            findings.Add($"Total valid downtime: {a.Summary.TotalDowntimeMinutes} min (avg {a.Summary.AverageDowntimeMinutes} min/record across {a.Accuracy.RecordsWithValidDowntime} valid observation(s)).");
        if (!string.IsNullOrWhiteSpace(a.Summary.MostCommonFailure))
            findings.Add($"Most common failure reason: {a.Summary.MostCommonFailure}.");
        if (a.HistoricalVsCurrent.IsCompatible)
            findings.Add(a.HistoricalVsCurrent.Message);
        if ((a.Anomalies?.Count ?? 0) > 0)
            findings.Add($"Detected {a.Anomalies!.Count} statistical anomaly/outlier observation(s).");

        var limitations = new List<string>(a.Notices);
        foreach (var sec in sectionStatuses.Where(x => x.Requested && !x.HasSufficientData))
            limitations.Add($"{sec.Title} omitted: {sec.StatusNote}");

        return new ReportPreviewDto(
            req.ReportName,
            req.ReportType,
            req.Format,
            a.ActiveScope,
            a.ScopeNotice,
            DateTime.UtcNow,
            applied,
            a.Filters,
            a.Summary,
            a.Accuracy,
            sectionStatuses,
            findings,
            limitations.Distinct().ToList(),
            dataset.Records.Take(25).ToList());
    }

    private static (bool HasData, string Note) EvaluateSectionAvailability(string key, ReportDatasetDto dataset)
    {
        var a = dataset.Analytics;
        return key switch
        {
            "records" => dataset.Records.Count > 0
                ? (true, $"{dataset.Records.Count} record(s) ready.")
                : (false, "No records match the current filters."),
            "machines" => a.MachineBreakdown.Count > 0
                ? (true, $"{a.MachineBreakdown.Count} machine(s) present.")
                : (false, "No machine identifiers found in these records."),
            "downtime" => a.Summary.HasDowntimeData
                ? (true, $"{a.Accuracy.RecordsWithValidDowntime} valid downtime record(s).")
                : (false, "No valid downtime duration values found."),
            "failures" => a.FailureDistribution.Count > 0
                ? (true, $"{a.FailureDistribution.Count} distinct failure type(s).")
                : (false, "No breakdown reason or fault code fields found."),
            "monthly" => a.MonthlyTrends.Count > 0
                ? (true, $"{a.MonthlyTrends.Count} monthly period(s) with valid dates.")
                : (false, "No records with valid extracted dates."),
            "yearly" => a.YearlyTrends.Count > 0
                ? (true, $"{a.YearlyTrends.Count} yearly period(s) with valid dates.")
                : (false, "No records with valid extracted dates."),
            "seasonal" => (a.SeasonalTrends?.Count ?? 0) > 0
                ? (true, $"{a.SeasonalTrends!.Count} seasonal bucket(s) with valid dates.")
                : (false, "No records with valid extracted dates for seasonal grouping."),
            "recurring" => (a.RecurringMachines?.Count ?? 0) > 0
                ? (true, $"{a.RecurringMachines!.Count} machine(s) with >= 2 breakdowns.")
                : (false, "No machines with >= 2 identifiable breakdowns."),
            "anomalies" => (a.Anomalies?.Count ?? 0) > 0
                ? (true, $"{a.Anomalies!.Count} statistical outlier(s) detected.")
                : (false, "Insufficient observations (>= 3 required) or no statistical outliers >= 1.8 std-dev."),
            "comparison" => a.HistoricalVsCurrent.IsCompatible
                ? (true, a.HistoricalVsCurrent.Message)
                : (false, a.HistoricalVsCurrent.Message),
            _ => (false, "Unknown section.")
        };
    }

    // ==================== PDF RENDERING (QuestPDF) ====================
    private static byte[] RenderPdf(ReportPreviewDto preview, ReportDatasetDto dataset, List<string> included)
    {
        var a = dataset.Analytics;
        var set = included.ToHashSet(StringComparer.OrdinalIgnoreCase);

        var doc = Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.Margin(32);
                page.DefaultTextStyle(x => x.FontSize(9.5f).FontColor("#0f172a"));

                page.Header().Column(col =>
                {
                    col.Item().Background("#000028").Padding(12).Row(row =>
                    {
                        row.RelativeItem().Column(c =>
                        {
                            c.Item().Text("HD2ED // HISTORICAL DATA TO ELECTRONIC DATA").FontSize(8.5f).FontColor("#00bedc").SemiBold();
                            c.Item().Text(preview.ReportName).FontSize(15).FontColor("#ffffff").Bold();
                        });
                        row.ConstantItem(150).AlignRight().Column(c =>
                        {
                            c.Item().Text($"Generated: {preview.GeneratedPreviewAt:yyyy-MM-dd HH:mm} UTC").FontSize(8).FontColor("#cbd5e1");
                            c.Item().Text($"Scope: {a.ActiveScope.ToUpperInvariant()}").FontSize(8).FontColor("#8ff5d1");
                        });
                    });
                    col.Item().Height(2).Background("#009999");
                });

                page.Content().PaddingVertical(10).Column(col =>
                {
                    col.Spacing(10);

                    // Applied Filters
                    col.Item().Border(1).BorderColor("#d2dbe4").Background("#f6f8fa").Padding(8).Column(fc =>
                    {
                        fc.Item().Text("APPLIED FILTERS & DATA SCOPE").FontSize(8).SemiBold().FontColor("#007780");
                        fc.Item().Text(string.Join("  |  ", preview.AppliedFilters.Select(kv => $"{kv.Key}: {kv.Value}"))).FontSize(8.5f);
                        fc.Item().Text(a.ScopeNotice).FontSize(8).FontColor("#526173");
                    });

                    // KPI Strip
                    col.Item().Row(row =>
                    {
                        row.Spacing(8);
                        void Kpi(string label, string val)
                        {
                            row.RelativeItem().Border(1).BorderColor("#d2dbe4").Padding(8).Column(kc =>
                            {
                                kc.Item().Text(label).FontSize(7.5f).FontColor("#526173").SemiBold();
                                kc.Item().Text(val).FontSize(13).Bold().FontColor("#000028");
                            });
                        }
                        Kpi("RECORDS ANALYSED", $"{a.Summary.TotalRecordsAnalysed} ({a.Summary.TotalFormsAnalysed} forms)");
                        Kpi("BREAKDOWNS", a.Summary.HasBreakdownData ? a.Summary.TotalBreakdowns.ToString() : "No data");
                        Kpi("TOTAL DOWNTIME", a.Summary.HasDowntimeData ? $"{a.Summary.TotalDowntimeMinutes} min" : "No data");
                        Kpi("TOP MACHINE", a.Summary.MostAffectedMachine ?? "—");
                    });

                    // Key Findings
                    col.Item().Column(kf =>
                    {
                        kf.Item().Text("EXECUTIVE SUMMARY & KEY FINDINGS").FontSize(10).Bold().FontColor("#000028");
                        foreach (var f in preview.KeyFindings)
                            kf.Item().Text($"• {f}").FontSize(9);
                    });

                    // Machine Breakdown Chart + Table
                    if (set.Contains("machines") && a.MachineBreakdown.Count > 0)
                    {
                        col.Item().Text("MACHINE-WISE ANALYSIS").FontSize(10).Bold().FontColor("#000028");
                        var bdItems = a.MachineBreakdown.Where(m => m.BreakdownCount > 0)
                            .Select(m => (m.Machine, (double)m.BreakdownCount)).Take(8).ToList();
                        if (bdItems.Count > 0)
                            col.Item().Svg(BuildPdfBarSvg("Breakdowns by Machine", bdItems, "#009999", ""));

                        col.Item().Table(t =>
                        {
                            t.ColumnsDefinition(cd =>
                            {
                                cd.RelativeColumn(2); cd.RelativeColumn(1); cd.RelativeColumn(1);
                                cd.RelativeColumn(1.3f); cd.RelativeColumn(1.2f); cd.RelativeColumn(1.5f);
                            });
                            PdfHeader(t, "Machine", "Records", "Breakdowns", "Downtime", "Avg (min)", "Source Forms");
                            foreach (var m in a.MachineBreakdown)
                            {
                                PdfRow(t, m.Machine, m.TotalRecords.ToString(), m.BreakdownCount.ToString(),
                                    m.ValidDowntimeCount > 0 ? $"{m.TotalDowntimeMinutes} min" : "Missing",
                                    m.AverageDowntimeMinutes?.ToString("0.##") ?? "—",
                                    string.Join(", ", m.SourceFormIds.Select(id => $"#{id}")));
                            }
                        });
                    }

                    // Downtime Chart
                    if (set.Contains("downtime") && a.Summary.HasDowntimeData)
                    {
                        var dtItems = a.MachineBreakdown.Where(m => m.ValidDowntimeCount > 0)
                            .Select(m => (m.Machine, m.TotalDowntimeMinutes)).Take(8).ToList();
                        if (dtItems.Count > 0)
                        {
                            col.Item().Text("DOWNTIME COMPARISON (MINUTES)").FontSize(10).Bold().FontColor("#000028");
                            col.Item().Svg(BuildPdfBarSvg("Total Downtime (min)", dtItems, "#e59500", " min"));
                        }
                    }

                    // Failure Reasons
                    if (set.Contains("failures") && a.FailureDistribution.Count > 0)
                    {
                        col.Item().Text("FAILURE REASON DISTRIBUTION").FontSize(10).Bold().FontColor("#000028");
                        col.Item().Svg(BuildPdfBarSvg("Failure Frequency",
                            a.FailureDistribution.Take(8).Select(f => (f.FailureType, (double)f.Count)).ToList(), "#d92d20", ""));
                        col.Item().Table(t =>
                        {
                            t.ColumnsDefinition(cd =>
                            {
                                cd.RelativeColumn(2.2f); cd.RelativeColumn(0.8f); cd.RelativeColumn(1);
                                cd.RelativeColumn(1.8f); cd.RelativeColumn(1.4f);
                            });
                            PdfHeader(t, "Failure Reason", "Count", "Repeated", "Machines", "Source Forms");
                            foreach (var f in a.FailureDistribution)
                            {
                                PdfRow(t, f.FailureType, f.Count.ToString(), f.IsRepeated ? "Yes" : "No",
                                    f.Machines.Count > 0 ? string.Join(", ", f.Machines) : "—",
                                    string.Join(", ", f.SourceFormIds.Select(id => $"#{id}")));
                            }
                        });
                    }

                    // Monthly / Yearly / Seasonal Trends
                    void AddTrendSection(string title, List<TimeTrendPointDto> pts)
                    {
                        col.Item().Text(title).FontSize(10).Bold().FontColor("#000028");
                        col.Item().Table(t =>
                        {
                            t.ColumnsDefinition(cd =>
                            {
                                cd.RelativeColumn(1.5f); cd.RelativeColumn(1); cd.RelativeColumn(1);
                                cd.RelativeColumn(1.3f); cd.RelativeColumn(1.6f);
                            });
                            PdfHeader(t, "Period", "Records", "Breakdowns", "Downtime", "Source Forms");
                            foreach (var p in pts)
                            {
                                PdfRow(t, p.Period, p.TotalRecords.ToString(), p.BreakdownCount.ToString(),
                                    p.ValidDowntimeCount > 0 ? $"{p.TotalDowntimeMinutes} min" : "Missing",
                                    string.Join(", ", p.SourceFormIds.Select(id => $"#{id}")));
                            }
                        });
                    }

                    if (set.Contains("monthly") && a.MonthlyTrends.Count > 0) AddTrendSection("MONTHLY MANUFACTURING TRENDS", a.MonthlyTrends);
                    if (set.Contains("yearly") && a.YearlyTrends.Count > 0) AddTrendSection("YEARLY MANUFACTURING TRENDS", a.YearlyTrends);

                    if (set.Contains("seasonal") && (a.SeasonalTrends?.Count ?? 0) > 0)
                    {
                        col.Item().Text("SEASONAL BREAKDOWN ANALYSIS").FontSize(10).Bold().FontColor("#000028");
                        col.Item().Table(t =>
                        {
                            t.ColumnsDefinition(cd =>
                            {
                                cd.RelativeColumn(1.8f); cd.RelativeColumn(0.9f); cd.RelativeColumn(1);
                                cd.RelativeColumn(1.2f); cd.RelativeColumn(1.5f); cd.RelativeColumn(1.4f);
                            });
                            PdfHeader(t, "Season", "Records", "Breakdowns", "Downtime", "Machines", "Source Forms");
                            foreach (var s in a.SeasonalTrends!)
                            {
                                PdfRow(t, s.Season, s.TotalRecords.ToString(), s.BreakdownCount.ToString(),
                                    s.ValidDowntimeCount > 0 ? $"{s.TotalDowntimeMinutes} min" : "Missing",
                                    s.Machines.Count > 0 ? string.Join(", ", s.Machines) : "—",
                                    string.Join(", ", s.SourceFormIds.Select(id => $"#{id}")));
                            }
                        });
                    }

                    // Recurring Machines
                    if (set.Contains("recurring") && (a.RecurringMachines?.Count ?? 0) > 0)
                    {
                        col.Item().Text("RECURRING MACHINE PROBLEMS").FontSize(10).Bold().FontColor("#000028");
                        col.Item().Table(t =>
                        {
                            t.ColumnsDefinition(cd =>
                            {
                                cd.RelativeColumn(1.6f); cd.RelativeColumn(1); cd.RelativeColumn(1.2f);
                                cd.RelativeColumn(2.2f); cd.RelativeColumn(1.4f);
                            });
                            PdfHeader(t, "Machine", "Breakdowns", "Downtime", "Repeated Failures", "Source Forms");
                            foreach (var rm in a.RecurringMachines!)
                            {
                                PdfRow(t, rm.Machine, rm.BreakdownCount.ToString(), $"{rm.TotalDowntimeMinutes} min",
                                    rm.RepeatedFailures.Count > 0 ? string.Join(", ", rm.RepeatedFailures) : "—",
                                    string.Join(", ", rm.SourceFormIds.Select(id => $"#{id}")));
                            }
                        });
                    }

                    // Anomalies
                    if (set.Contains("anomalies") && (a.Anomalies?.Count ?? 0) > 0)
                    {
                        col.Item().Text("ANOMALY DETECTION RESULTS").FontSize(10).Bold().FontColor("#000028");
                        col.Item().Table(t =>
                        {
                            t.ColumnsDefinition(cd =>
                            {
                                cd.RelativeColumn(1.4f); cd.RelativeColumn(1.2f); cd.RelativeColumn(0.9f);
                                cd.RelativeColumn(2.6f); cd.RelativeColumn(1.3f);
                            });
                            PdfHeader(t, "Metric", "Scope", "Value", "Detail", "Source");
                            foreach (var an in a.Anomalies!)
                            {
                                PdfRow(t, an.Metric, an.ScopeLabel, an.Value.ToString("0.##"),
                                    an.Description, $"#{an.SourceFormId} ({an.SourceFileName})");
                            }
                        });
                    }

                    // Historical vs Current Comparison
                    if (set.Contains("comparison") && a.HistoricalVsCurrent.IsCompatible)
                    {
                        var c = a.HistoricalVsCurrent;
                        col.Item().Text("HISTORICAL VS CURRENT COMPARISON").FontSize(10).Bold().FontColor("#000028");
                        col.Item().Text(c.Message).FontSize(8.5f);
                        col.Item().Table(t =>
                        {
                            t.ColumnsDefinition(cd =>
                            {
                                cd.RelativeColumn(2); cd.RelativeColumn(1); cd.RelativeColumn(1);
                                cd.RelativeColumn(1.3f); cd.RelativeColumn(1.2f);
                            });
                            PdfHeader(t, "Era", "Records", "Breakdowns", "Total Downtime", "Avg Downtime");
                            PdfRow(t, c.Historical.Label, c.Historical.RecordCount.ToString(), c.Historical.BreakdownCount.ToString(),
                                c.Historical.ValidDowntimeCount > 0 ? $"{c.Historical.TotalDowntimeMinutes} min" : "Missing",
                                c.Historical.AverageDowntimeMinutes?.ToString("0.##") ?? "—");
                            PdfRow(t, c.Current.Label, c.Current.RecordCount.ToString(), c.Current.BreakdownCount.ToString(),
                                c.Current.ValidDowntimeCount > 0 ? $"{c.Current.TotalDowntimeMinutes} min" : "Missing",
                                c.Current.AverageDowntimeMinutes?.ToString("0.##") ?? "—");
                        });
                    }

                    // Supporting Records Traceability
                    if (set.Contains("records") && dataset.Records.Count > 0)
                    {
                        col.Item().Text($"SUPPORTING SOURCE RECORDS ({dataset.Records.Count})").FontSize(10).Bold().FontColor("#000028");
                        col.Item().Table(t =>
                        {
                            t.ColumnsDefinition(cd =>
                            {
                                cd.RelativeColumn(0.7f); cd.RelativeColumn(2); cd.RelativeColumn(1.1f);
                                cd.RelativeColumn(1.2f); cd.RelativeColumn(3);
                            });
                            PdfHeader(t, "Form", "Source File", "Date", "Machine", "Key Extracted Fields");
                            foreach (var r in dataset.Records.Take(100))
                            {
                                var snippet = string.Join("; ", r.FieldPairs
                                    .Where(p => p.Labeled && !string.IsNullOrWhiteSpace(p.Value))
                                    .Take(5)
                                    .Select(p => $"{p.OriginalName}={p.Value}"));
                                PdfRow(t, $"#{r.FormId}", r.FileName,
                                    r.EventDate?.ToString("yyyy-MM-dd") ?? "Missing",
                                    r.Machine ?? "—",
                                    string.IsNullOrWhiteSpace(snippet) ? $"{r.FieldPairs.Count} fields" : snippet);
                            }
                        });
                    }

                    // Data Limitations & Missing-Data Notes
                    if (preview.Limitations.Count > 0)
                    {
                        col.Item().Border(1).BorderColor("#e59500").Background("#fffbeb").Padding(8).Column(lc =>
                        {
                            lc.Item().Text("DATA LIMITATIONS & MISSING-DATA NOTES").FontSize(8.5f).Bold().FontColor("#92400e");
                            foreach (var note in preview.Limitations)
                                lc.Item().Text($"• {note}").FontSize(8).FontColor("#78350f");
                        });
                    }
                });

                page.Footer().AlignCenter().Text(x =>
                {
                    x.Span("HD2ED Traceable Report · Page ").FontSize(8).FontColor("#64748b");
                    x.CurrentPageNumber().FontSize(8).FontColor("#64748b");
                    x.Span(" of ").FontSize(8).FontColor("#64748b");
                    x.TotalPages().FontSize(8).FontColor("#64748b");
                });
            });
        });

        return doc.GeneratePdf();
    }

    private static void PdfHeader(TableDescriptor t, params string[] cols)
    {
        t.Header(h =>
        {
            foreach (var c in cols)
            {
                h.Cell().Background("#000028").Padding(5)
                    .Text(c).FontSize(8).SemiBold().FontColor("#ffffff");
            }
        });
    }

    private static void PdfRow(TableDescriptor t, params string[] cols)
    {
        foreach (var c in cols)
        {
            t.Cell().BorderBottom(0.5f).BorderColor("#d2dbe4").Padding(4)
                .Text(c).FontSize(8);
        }
    }

    private static string BuildPdfBarSvg(string title, List<(string Label, double Value)> items, string colorHex, string unit)
    {
        double max = Math.Max(items.Max(x => x.Value), 1);
        int width = 520, rowH = 22, padL = 135, padR = 75, padT = 22;
        int height = padT + items.Count * rowH + 8;
        int barMax = width - padL - padR;

        var sb = new StringBuilder();
        sb.Append($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{width}\" height=\"{height}\" viewBox=\"0 0 {width} {height}\">");
        sb.Append($"<text x=\"0\" y=\"14\" font-size=\"10\" font-weight=\"bold\" fill=\"#000028\">{SecurityElement.Escape(title)}</text>");

        for (int i = 0; i < items.Count; i++)
        {
            var (lbl, val) = items[i];
            int y = padT + i * rowH;
            double bw = Math.Max(2, (val / max) * barMax);
            var shortLbl = lbl.Length > 20 ? lbl[..19] + "..." : lbl;
            sb.Append($"<text x=\"{padL - 6}\" y=\"{y + 13}\" text-anchor=\"end\" font-size=\"9\" fill=\"#1e293b\">{SecurityElement.Escape(shortLbl)}</text>");
            sb.Append($"<rect x=\"{padL}\" y=\"{y + 3}\" width=\"{barMax}\" height=\"12\" fill=\"#e2e8f0\"/>");
            sb.Append($"<rect x=\"{padL}\" y=\"{y + 3}\" width=\"{bw.ToString("0.##", CultureInfo.InvariantCulture)}\" height=\"12\" fill=\"{colorHex}\"/>");
            sb.Append($"<text x=\"{padL + barMax + 6}\" y=\"{y + 13}\" font-size=\"9\" fill=\"#0f172a\">{val.ToString("0.##", CultureInfo.InvariantCulture)}{SecurityElement.Escape(unit)}</text>");
        }
        sb.Append("</svg>");
        return sb.ToString();
    }

    // ==================== EXCEL RENDERING (ClosedXML) ====================
    private static byte[] RenderExcel(ReportPreviewDto preview, ReportDatasetDto dataset, List<string> included)
    {
        using var wb = new XLWorkbook();
        var a = dataset.Analytics;
        var set = included.ToHashSet(StringComparer.OrdinalIgnoreCase);

        // 1. Summary & Limitations
        var wsSum = wb.Worksheets.Add("Summary & Limitations");
        wsSum.Cell(1, 1).Value = preview.ReportName;
        wsSum.Cell(1, 1).Style.Font.Bold = true;
        wsSum.Cell(1, 1).Style.Font.FontSize = 14;
        wsSum.Cell(2, 1).Value = "Generated At (UTC)";
        wsSum.Cell(2, 2).Value = preview.GeneratedPreviewAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        wsSum.Cell(3, 1).Value = "Data Scope";
        wsSum.Cell(3, 2).Value = a.ScopeNotice;
        wsSum.Cell(4, 1).Value = "Applied Filters";
        wsSum.Cell(4, 2).Value = string.Join(" | ", preview.AppliedFilters.Select(kv => $"{kv.Key}={kv.Value}"));
        wsSum.Cell(5, 1).Value = "Records Analysed";
        wsSum.Cell(5, 2).Value = a.Summary.TotalRecordsAnalysed;
        wsSum.Cell(6, 1).Value = "Forms Analysed";
        wsSum.Cell(6, 2).Value = a.Summary.TotalFormsAnalysed;
        wsSum.Cell(7, 1).Value = "Total Breakdowns";
        wsSum.Cell(7, 2).Value = a.Summary.HasBreakdownData ? a.Summary.TotalBreakdowns : "No data";
        wsSum.Cell(8, 1).Value = "Total Downtime (min)";
        wsSum.Cell(8, 2).Value = a.Summary.HasDowntimeData ? a.Summary.TotalDowntimeMinutes : "No data";
        wsSum.Cell(9, 1).Value = "Duplicates Excluded";
        wsSum.Cell(9, 2).Value = a.Accuracy.DuplicatesExcluded;
        wsSum.Cell(10, 1).Value = "Missing/Invalid Dates Excluded";
        wsSum.Cell(10, 2).Value = a.Accuracy.RecordsExcludedInvalidOrMissingDate;

        int row = 12;
        wsSum.Cell(row++, 1).Value = "Data Limitations & Notes";
        wsSum.Cell(row - 1, 1).Style.Font.Bold = true;
        if (preview.Limitations.Count == 0)
            wsSum.Cell(row++, 1).Value = "None.";
        else
            foreach (var l in preview.Limitations) wsSum.Cell(row++, 1).Value = l;
        wsSum.Columns().AdjustToContents();

        // 2. Filtered Records (dynamic schema columns + original/standardized)
        var wsRec = wb.Worksheets.Add("Filtered Records");
        var dynamicCols = dataset.Records
            .SelectMany(r => r.FieldPairs.Where(p => p.Labeled))
            .Select(p => p.StandardizedName == p.OriginalName ? p.OriginalName : $"{p.OriginalName} [{p.StandardizedName}]")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x)
            .ToList();

        var recHeaders = new List<string>
        {
            "FormId", "FileName", "SourceType", "ProcessedAt", "EventDate",
            "Machine", "FailureReason", "DowntimeMinutes", "Department", "Shift", "IsBreakdown"
        };
        recHeaders.AddRange(dynamicCols);

        WriteHeaders(wsRec, recHeaders);
        for (int i = 0; i < dataset.Records.Count; i++)
        {
            var r = dataset.Records[i];
            int rIdx = i + 2;
            wsRec.Cell(rIdx, 1).Value = r.FormId;
            wsRec.Cell(rIdx, 2).Value = r.FileName;
            wsRec.Cell(rIdx, 3).Value = r.SourceType;
            wsRec.Cell(rIdx, 4).Value = r.ProcessedAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            wsRec.Cell(rIdx, 5).Value = r.EventDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";
            wsRec.Cell(rIdx, 6).Value = r.Machine ?? "";
            wsRec.Cell(rIdx, 7).Value = r.FailureReason ?? "";
            if (r.DowntimeMinutes.HasValue) wsRec.Cell(rIdx, 8).Value = r.DowntimeMinutes.Value;
            wsRec.Cell(rIdx, 9).Value = r.Department ?? "";
            wsRec.Cell(rIdx, 10).Value = r.Shift ?? "";
            wsRec.Cell(rIdx, 11).Value = r.IsBreakdown;

            var pairLookup = r.FieldPairs.Where(p => p.Labeled)
                .GroupBy(p => p.StandardizedName == p.OriginalName ? p.OriginalName : $"{p.OriginalName} [{p.StandardizedName}]", StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => string.Join("; ", g.Select(x => x.Value)), StringComparer.OrdinalIgnoreCase);

            for (int c = 0; c < dynamicCols.Count; c++)
            {
                if (pairLookup.TryGetValue(dynamicCols[c], out var val))
                    wsRec.Cell(rIdx, 12 + c).Value = val;
            }
        }
        wsRec.Columns().AdjustToContents();

        // 3. Original vs Standardized Field Traceability
        var wsTrace = wb.Worksheets.Add("Original vs Standardized");
        WriteHeaders(wsTrace, ["FormId", "FileName", "OriginalName", "StandardizedName", "Value", "DataType", "Confidence", "Page", "Labeled"]);
        int tr = 2;
        foreach (var r in dataset.Records)
        {
            foreach (var p in r.FieldPairs)
            {
                wsTrace.Cell(tr, 1).Value = r.FormId;
                wsTrace.Cell(tr, 2).Value = r.FileName;
                wsTrace.Cell(tr, 3).Value = p.OriginalName;
                wsTrace.Cell(tr, 4).Value = p.StandardizedName;
                wsTrace.Cell(tr, 5).Value = p.Value;
                wsTrace.Cell(tr, 6).Value = p.DataType;
                if (p.Confidence.HasValue) wsTrace.Cell(tr, 7).Value = Math.Round(p.Confidence.Value, 4);
                wsTrace.Cell(tr, 8).Value = p.Page;
                wsTrace.Cell(tr, 9).Value = p.Labeled;
                tr++;
            }
        }
        wsTrace.Columns().AdjustToContents();

        // 4. Standardized Variables Registry
        var wsVars = wb.Worksheets.Add("Standardized Variables");
        WriteHeaders(wsVars, ["VariableId", "OriginalName", "StandardizedName", "TargetFieldName", "DataType", "Status", "Required", "Approved", "Occurrences", "Forms"]);
        for (int i = 0; i < dataset.StandardizedVariables.Count; i++)
        {
            var v = dataset.StandardizedVariables[i];
            int vi = i + 2;
            wsVars.Cell(vi, 1).Value = v.VariableId;
            wsVars.Cell(vi, 2).Value = v.OriginalName;
            wsVars.Cell(vi, 3).Value = v.StandardizedName ?? "";
            wsVars.Cell(vi, 4).Value = v.TargetFieldName ?? "";
            wsVars.Cell(vi, 5).Value = v.DataType;
            wsVars.Cell(vi, 6).Value = v.RegistryStatus;
            wsVars.Cell(vi, 7).Value = v.IsRequired;
            wsVars.Cell(vi, 8).Value = v.ApprovedForIntegration;
            wsVars.Cell(vi, 9).Value = v.OccurrenceCount;
            wsVars.Cell(vi, 10).Value = v.FormCount;
        }
        wsVars.Columns().AdjustToContents();

        // 5. Machine Breakdown
        if ((set.Contains("machines") || set.Contains("downtime")) && a.MachineBreakdown.Count > 0)
        {
            var wsM = wb.Worksheets.Add("Machine Breakdown");
            WriteHeaders(wsM, ["Machine", "TotalRecords", "BreakdownCount", "ValidDowntimeCount", "MissingDowntimeCount", "TotalDowntimeMin", "AvgDowntimeMin", "SourceFormIds"]);
            for (int i = 0; i < a.MachineBreakdown.Count; i++)
            {
                var m = a.MachineBreakdown[i];
                int mi = i + 2;
                wsM.Cell(mi, 1).Value = m.Machine;
                wsM.Cell(mi, 2).Value = m.TotalRecords;
                wsM.Cell(mi, 3).Value = m.BreakdownCount;
                wsM.Cell(mi, 4).Value = m.ValidDowntimeCount;
                wsM.Cell(mi, 5).Value = m.MissingDowntimeCount;
                wsM.Cell(mi, 6).Value = m.TotalDowntimeMinutes;
                if (m.AverageDowntimeMinutes.HasValue) wsM.Cell(mi, 7).Value = m.AverageDowntimeMinutes.Value;
                wsM.Cell(mi, 8).Value = string.Join(", ", m.SourceFormIds.Select(id => $"#{id}"));
            }
            wsM.Columns().AdjustToContents();
        }

        // 6. Failure Reasons
        if (set.Contains("failures") && a.FailureDistribution.Count > 0)
        {
            var wsF = wb.Worksheets.Add("Failure Reasons");
            WriteHeaders(wsF, ["FailureType", "Count", "IsRepeated", "TotalDowntimeMin", "Machines", "SourceFormIds"]);
            for (int i = 0; i < a.FailureDistribution.Count; i++)
            {
                var f = a.FailureDistribution[i];
                int fi = i + 2;
                wsF.Cell(fi, 1).Value = f.FailureType;
                wsF.Cell(fi, 2).Value = f.Count;
                wsF.Cell(fi, 3).Value = f.IsRepeated;
                if (f.TotalDowntimeMinutes.HasValue) wsF.Cell(fi, 4).Value = f.TotalDowntimeMinutes.Value;
                wsF.Cell(fi, 5).Value = string.Join(", ", f.Machines);
                wsF.Cell(fi, 6).Value = string.Join(", ", f.SourceFormIds.Select(id => $"#{id}"));
            }
            wsF.Columns().AdjustToContents();
        }

        // 7. Seasonal & Trends
        if ((a.SeasonalTrends?.Count ?? 0) > 0 || a.MonthlyTrends.Count > 0 || a.YearlyTrends.Count > 0)
        {
            var wsT = wb.Worksheets.Add("Trends & Seasonal");
            WriteHeaders(wsT, ["Granularity", "PeriodOrSeason", "TotalRecords", "BreakdownCount", "TotalDowntimeMin", "ValidDowntimeCount", "SourceFormIds"]);
            int ti = 2;
            foreach (var p in a.MonthlyTrends)
            {
                wsT.Cell(ti, 1).Value = "Monthly"; wsT.Cell(ti, 2).Value = p.Period; wsT.Cell(ti, 3).Value = p.TotalRecords;
                wsT.Cell(ti, 4).Value = p.BreakdownCount; wsT.Cell(ti, 5).Value = p.TotalDowntimeMinutes; wsT.Cell(ti, 6).Value = p.ValidDowntimeCount;
                wsT.Cell(ti++, 7).Value = string.Join(", ", p.SourceFormIds.Select(id => $"#{id}"));
            }
            foreach (var p in a.YearlyTrends)
            {
                wsT.Cell(ti, 1).Value = "Yearly"; wsT.Cell(ti, 2).Value = p.Period; wsT.Cell(ti, 3).Value = p.TotalRecords;
                wsT.Cell(ti, 4).Value = p.BreakdownCount; wsT.Cell(ti, 5).Value = p.TotalDowntimeMinutes; wsT.Cell(ti, 6).Value = p.ValidDowntimeCount;
                wsT.Cell(ti++, 7).Value = string.Join(", ", p.SourceFormIds.Select(id => $"#{id}"));
            }
            foreach (var s in a.SeasonalTrends ?? [])
            {
                wsT.Cell(ti, 1).Value = "Seasonal"; wsT.Cell(ti, 2).Value = s.Season; wsT.Cell(ti, 3).Value = s.TotalRecords;
                wsT.Cell(ti, 4).Value = s.BreakdownCount; wsT.Cell(ti, 5).Value = s.TotalDowntimeMinutes; wsT.Cell(ti, 6).Value = s.ValidDowntimeCount;
                wsT.Cell(ti++, 7).Value = string.Join(", ", s.SourceFormIds.Select(id => $"#{id}"));
            }
            wsT.Columns().AdjustToContents();
        }

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    private static void WriteHeaders(IXLWorksheet ws, IReadOnlyList<string> headers)
    {
        for (int i = 0; i < headers.Count; i++)
        {
            var cell = ws.Cell(1, i + 1);
            cell.Value = headers[i];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#000028");
            cell.Style.Font.FontColor = XLColor.White;
        }
    }

    // ==================== CSV RENDERING (UTF-8 BOM + RFC 4180) ====================
    private static byte[] RenderCsv(string csvTarget, ReportDatasetDto dataset)
    {
        var sb = new StringBuilder();
        var a = dataset.Analytics;

        static string Esc(object? val)
        {
            var s = Convert.ToString(val, CultureInfo.InvariantCulture) ?? "";
            if (s.Contains('"') || s.Contains(',') || s.Contains('\n') || s.Contains('\r'))
                return $"\"{s.Replace("\"", "\"\"")}\"";
            return s;
        }

        void Line(params object?[] cols) => sb.AppendLine(string.Join(",", cols.Select(Esc)));

        switch (csvTarget)
        {
            case "machines":
            case "downtime":
                Line("Machine", "TotalRecords", "BreakdownCount", "ValidDowntimeCount", "MissingDowntimeCount", "TotalDowntimeMinutes", "AverageDowntimeMinutes", "SourceFormIds");
                foreach (var m in a.MachineBreakdown)
                    Line(m.Machine, m.TotalRecords, m.BreakdownCount, m.ValidDowntimeCount, m.MissingDowntimeCount, m.TotalDowntimeMinutes, m.AverageDowntimeMinutes, string.Join(";", m.SourceFormIds.Select(id => $"#{id}")));
                break;

            case "failures":
                Line("FailureType", "Count", "IsRepeated", "TotalDowntimeMinutes", "Machines", "SourceFormIds");
                foreach (var f in a.FailureDistribution)
                    Line(f.FailureType, f.Count, f.IsRepeated, f.TotalDowntimeMinutes, string.Join(";", f.Machines), string.Join(";", f.SourceFormIds.Select(id => $"#{id}")));
                break;

            case "seasonal":
                Line("Season", "TotalRecords", "BreakdownCount", "TotalDowntimeMinutes", "ValidDowntimeCount", "Machines", "SourceFormIds");
                foreach (var s in a.SeasonalTrends ?? [])
                    Line(s.Season, s.TotalRecords, s.BreakdownCount, s.TotalDowntimeMinutes, s.ValidDowntimeCount, string.Join(";", s.Machines), string.Join(";", s.SourceFormIds.Select(id => $"#{id}")));
                break;

            case "monthly":
                Line("Month", "TotalRecords", "BreakdownCount", "TotalDowntimeMinutes", "ValidDowntimeCount", "SourceFormIds");
                foreach (var p in a.MonthlyTrends)
                    Line(p.Period, p.TotalRecords, p.BreakdownCount, p.TotalDowntimeMinutes, p.ValidDowntimeCount, string.Join(";", p.SourceFormIds.Select(id => $"#{id}")));
                break;

            case "yearly":
                Line("Year", "TotalRecords", "BreakdownCount", "TotalDowntimeMinutes", "ValidDowntimeCount", "SourceFormIds");
                foreach (var p in a.YearlyTrends)
                    Line(p.Period, p.TotalRecords, p.BreakdownCount, p.TotalDowntimeMinutes, p.ValidDowntimeCount, string.Join(";", p.SourceFormIds.Select(id => $"#{id}")));
                break;

            default: // "records"
                var dynCols = dataset.Records
                    .SelectMany(r => r.FieldPairs.Where(p => p.Labeled))
                    .Select(p => p.StandardizedName == p.OriginalName ? p.OriginalName : $"{p.OriginalName} [{p.StandardizedName}]")
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(x => x)
                    .ToList();

                var hdr = new List<object?> { "FormId", "FileName", "SourceType", "ProcessedAt", "EventDate", "Machine", "FailureReason", "DowntimeMinutes", "Department", "Shift", "IsBreakdown" };
                hdr.AddRange(dynCols);
                Line([.. hdr]);

                foreach (var r in dataset.Records)
                {
                    var lookup = r.FieldPairs.Where(p => p.Labeled)
                        .GroupBy(p => p.StandardizedName == p.OriginalName ? p.OriginalName : $"{p.OriginalName} [{p.StandardizedName}]", StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(g => g.Key, g => string.Join("; ", g.Select(x => x.Value)), StringComparer.OrdinalIgnoreCase);

                    var row = new List<object?>
                    {
                        r.FormId, r.FileName, r.SourceType,
                        r.ProcessedAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                        r.EventDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "",
                        r.Machine ?? "", r.FailureReason ?? "", r.DowntimeMinutes, r.Department ?? "", r.Shift ?? "", r.IsBreakdown
                    };
                    foreach (var c in dynCols)
                        row.Add(lookup.GetValueOrDefault(c, ""));
                    Line([.. row]);
                }
                break;
        }

        var preamble = Encoding.UTF8.GetPreamble();
        var body = Encoding.UTF8.GetBytes(sb.ToString());
        var result = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, result, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, result, preamble.Length, body.Length);
        return result;
    }

    private static T? Deserialize<T>(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return default;
        try { return JsonSerializer.Deserialize<T>(json, JsonOpts); }
        catch (JsonException) { return default; }
    }

    private sealed record NormalizedReportRequest(
        string ReportName,
        string ReportType,
        string Format,
        string CsvTarget,
        string? Scope,
        string? Machine,
        DateTime? DateFrom,
        DateTime? DateTo,
        string? FailureType,
        string? Department,
        string? Shift,
        string? CustomField,
        string? CustomValue,
        List<string> RequestedSections);
}
