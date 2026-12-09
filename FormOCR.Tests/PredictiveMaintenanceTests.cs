using System.Text.Json;
using FormOCR.Api.Data;
using FormOCR.Api.Services;
using FormOCR.Core;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace FormOCR.Tests;

public class PredictiveMaintenanceTests : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly FormOcrDbContext _db;

    public PredictiveMaintenanceTests()
    {
        _conn = new SqliteConnection("Data Source=:memory:");
        _conn.Open();
        var opts = new DbContextOptionsBuilder<FormOcrDbContext>()
            .UseSqlite(_conn)
            .Options;
        _db = new FormOcrDbContext(opts);
        _db.Database.EnsureCreated();
        _db.EnsureRegistryTables();
    }

    public void Dispose()
    {
        _db.Dispose();
        _conn.Dispose();
    }

    [Fact]
    public async Task Evaluate_WithInsufficientData_BlocksFakePredictionsAndExplainsMissingPrerequisites()
    {
        _db.FormRecords.AddRange(
            new FormRecord
            {
                FileName = "prod_1.png", SourceType = "image",
                ProcessedAt = DateTime.UtcNow.AddDays(-2), FieldCount = 3,
                FieldsJson = JsonSerializer.Serialize(new List<FormField>
                {
                    new() { Name = "Machine", Value = "LATHE-02", Labeled = true },
                    new() { Name = "Date", Value = "03-12-2010", Labeled = true },
                    new() { Name = "Quantity", Value = "34", Labeled = true }
                })
            },
            new FormRecord
            {
                FileName = "prod_2.png", SourceType = "image",
                ProcessedAt = DateTime.UtcNow, FieldCount = 3,
                FieldsJson = JsonSerializer.Serialize(new List<FormField>
                {
                    new() { Name = "Machine", Value = "TP01203", Labeled = true },
                    new() { Name = "Date", Value = "19/02/2026", Labeled = true },
                    new() { Name = "Quantity", Value = "399", Labeled = true }
                })
            });
        await _db.SaveChangesAsync();

        var svc = new PredictiveMaintenanceService(_db, new AnalyticsService(_db, new FieldDiscoveryService(_db)));
        var res = await svc.EvaluateAsync(new PredictiveRunRequest(SavePredictions: true));

        Assert.False(res.Assessment.CanEstimateBreakdownRisk);
        Assert.False(res.Assessment.CanForecastDowntime);
        Assert.False(res.BreakdownModelSupported);
        Assert.False(res.DowntimeForecast.Supported);
        Assert.Empty(res.BreakdownRisks);
        Assert.NotEmpty(res.Assessment.MissingPrerequisites);

        // Historical health indicators still available and marked strictly historical
        Assert.Equal(2, res.HealthIndicators.Count);
        Assert.All(res.HealthIndicators, h => Assert.True(h.IsHistoricalOnly));

        // Must NOT persist fake predictions
        Assert.Empty(await svc.GetHistoryAsync());
    }

    [Fact]
    public async Task Evaluate_WithSufficientChronologicalData_TrainsEvaluatesForecastsAndTracksOutcomes()
    {
        var entries = new (string Machine, string Date, bool Breakdown, string? Reason, string Downtime)[]
        {
            ("MILL-02", "05/01/2026", false, null, "0 mins"),
            ("CNC-04",  "10/01/2026", true,  "Seal Leak", "30 mins"),
            ("MILL-02", "18/01/2026", false, null, "0 mins"),
            ("CNC-04",  "04/02/2026", false, null, "0 mins"),
            ("CNC-04",  "15/02/2026", true,  "Seal Leak", "45 mins"),
            ("MILL-02", "22/02/2026", false, null, "0 mins"),
            ("MILL-02", "08/03/2026", true,  "Belt Wear", "20 mins"),
            ("CNC-04",  "16/03/2026", true,  "Seal Leak", "60 mins"),
            ("MILL-02", "24/03/2026", false, null, "0 mins"),
            ("CNC-04",  "06/04/2026", false, null, "0 mins"),
            ("CNC-04",  "19/04/2026", true,  "Seal Leak", "75 mins"),
            ("MILL-02", "25/04/2026", false, null, "0 mins"),
            ("MILL-02", "09/05/2026", false, null, "0 mins"),
            ("CNC-04",  "20/05/2026", true,  "Seal Leak", "90 mins"),
            ("MILL-02", "05/06/2026", false, null, "0 mins"),
            ("CNC-04",  "18/06/2026", true,  "Seal Leak", "110 mins")
        };

        for (int i = 0; i < entries.Length; i++)
        {
            var e = entries[i];
            var fields = new List<FormField>
            {
                new() { Name = "Machine ID", Value = e.Machine, Labeled = true },
                new() { Name = "Date", Value = e.Date, Labeled = true },
                new() { Name = "Downtime", Value = e.Downtime, Labeled = true },
                new() { Name = "Status", Value = e.Breakdown ? "Breakdown" : "OK", Labeled = true }
            };
            if (e.Reason is not null)
                fields.Add(new FormField { Name = "Breakdown Reason", Value = e.Reason, Labeled = true });

            _db.FormRecords.Add(new FormRecord
            {
                FileName = $"log_{i + 1:00}.png",
                SourceType = "image",
                ProcessedAt = DateTime.UtcNow.AddMinutes(-entries.Length + i),
                FieldCount = fields.Count,
                FieldsJson = JsonSerializer.Serialize(fields)
            });
        }
        await _db.SaveChangesAsync();

        var svc = new PredictiveMaintenanceService(_db, new AnalyticsService(_db, new FieldDiscoveryService(_db)));
        var res = await svc.EvaluateAsync(new PredictiveRunRequest(HorizonDays: 30, ForecastMonths: 2, SavePredictions: true));

        Assert.True(res.Assessment.CanEstimateBreakdownRisk);
        Assert.True(res.Assessment.CanForecastDowntime);
        Assert.True(res.BreakdownModelSupported);
        Assert.NotNull(res.BreakdownEvaluation);
        Assert.Equal(16, res.BreakdownEvaluation!.TrainCount + res.BreakdownEvaluation.HoldoutCount);
        Assert.NotNull(res.BreakdownEvaluation.ModelAccuracy);
        Assert.NotNull(res.BreakdownEvaluation.BaselineAccuracy);

        // CNC-04 (6 breakdowns, recurring Seal Leak) should rank higher risk than MILL-02 (1 breakdown)
        var cncRisk = Assert.Single(res.BreakdownRisks, r => r.Machine == "CNC-04");
        var millRisk = Assert.Single(res.BreakdownRisks, r => r.Machine == "MILL-02");
        Assert.True(cncRisk.RiskProbability > millRisk.RiskProbability);
        Assert.NotEmpty(cncRisk.ContributingFactors);

        // Health indicators check: MTBB and recurring failures
        var cncInd = Assert.Single(res.HealthIndicators, h => h.Machine == "CNC-04");
        Assert.Equal(6, cncInd.BreakdownCount);
        Assert.NotNull(cncInd.MeanTimeBetweenBreakdownsDays);
        Assert.Contains("Seal Leak (6x)", cncInd.RecurringFailures);

        // Downtime forecast: 6 historical months + 2 forecasted months
        Assert.True(res.DowntimeForecast.Supported);
        Assert.Equal(6, res.DowntimeForecast.Series.Count(s => !s.IsForecast));
        Assert.Equal(2, res.DowntimeForecast.Series.Count(s => s.IsForecast));
        Assert.NotNull(res.DowntimeForecast.Evaluation!.ModelMae);
        Assert.NotNull(res.DowntimeForecast.Evaluation.BaselineMae);

        // Predictions saved to history & outcome recording works
        var hist = await svc.GetHistoryAsync();
        Assert.Equal(4, hist.Count); // 2 machines + 2 monthly forecasts

        var cncPred = hist.First(h => h.Machine == "CNC-04" && h.PredictionType == "breakdown_risk");
        var updated = await svc.RecordOutcomeAsync(cncPred.Id, "breakdown_occurred", "Seal replaced on 2026-07-02");
        Assert.NotNull(updated);
        Assert.Equal("breakdown_occurred", updated!.ActualOutcome);
        Assert.NotNull(updated.OutcomeRecordedAt);
    }
}
