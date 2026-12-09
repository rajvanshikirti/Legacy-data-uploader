using System.Text.Json;
using FormOCR.Api.Controllers;
using FormOCR.Api.Data;
using FormOCR.Api.Services;
using FormOCR.Core;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace FormOCR.Tests;

public class FieldDiscoveryTests : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly FormOcrDbContext _db;

    public FieldDiscoveryTests()
    {
        _conn = new SqliteConnection("Data Source=:memory:");
        _conn.Open();
        var opts = new DbContextOptionsBuilder<FormOcrDbContext>()
            .UseSqlite(_conn)
            .Options;
        _db = new FormOcrDbContext(opts);
        _db.Database.EnsureCreated();
        _db.EnsureRegistryTables(); // verify idempotency on already-created DB
    }

    public void Dispose()
    {
        _db.Dispose();
        _conn.Dispose();
    }

    [Fact]
    public async Task Discovery_FindsUnexpectedVariablesTracksFrequencyAndPreservesFieldsJson()
    {
        var originalJson1 = JsonSerializer.Serialize(new List<FormField>
        {
            new() { Name = "Machine ID", Value = "CNC-04", Confidence = 0.98, Page = 1, Labeled = true },
            new() { Name = "Ambient Temp", Value = "4.5", Confidence = 0.91, Page = 1, Labeled = true },
            new() { Name = "Text 1", Value = "HEADER LINE", Confidence = 0.99, Page = 1, Labeled = false }
        });
        var originalJson2 = JsonSerializer.Serialize(new List<FormField>
        {
            new() { Name = "Machine No", Value = "MILL-02", Confidence = 0.94, Page = 1, Labeled = true },
            new() { Name = "Ambient Temp", Value = "3.2", Confidence = 0.90, Page = 1, Labeled = true },
            new() { Name = "Coolant Pressure", Value = "120", Confidence = 0.89, Page = 1, Labeled = true }
        });

        _db.FormRecords.AddRange(
            new FormRecord { FileName = "form1.png", SourceType = "image", ProcessedAt = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc), FieldCount = 3, FieldsJson = originalJson1 },
            new FormRecord { FileName = "form2.png", SourceType = "image", ProcessedAt = new DateTime(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc), FieldCount = 3, FieldsJson = originalJson2 });
        await _db.SaveChangesAsync();

        var svc = new FieldDiscoveryService(_db);
        var (addedVars, addedSuggestions) = await svc.SyncAsync();
        var dash = await svc.GetDashboardAsync(addedVars, addedSuggestions);

        Assert.Equal(2, dash.TotalFormsScanned);
        // Machine ID, Ambient Temp, Machine No, Coolant Pressure (generic Text 1 excluded)
        Assert.Equal(4, dash.TotalVariables);
        Assert.Equal(4, dash.NewVariables);
        Assert.Equal(0, dash.RegisteredVariables);
        Assert.True(dash.PendingSuggestions >= 1);

        var temp = Assert.Single(dash.Variables, v => v.OriginalName == "Ambient Temp");
        Assert.Equal(2, temp.OccurrenceCount);
        Assert.Equal(2, temp.FormCount);
        Assert.Equal("number", temp.DataType);
        Assert.Equal(2, temp.SourceForms.Count);

        var coolant = Assert.Single(dash.Variables, v => v.OriginalName == "Coolant Pressure");
        Assert.Equal(1, coolant.FormCount);
        Assert.Equal("new", coolant.Status);

        // Machine No <-> Machine ID must be suggested as pending, NOT auto-merged
        var machSug = Assert.Single(dash.Suggestions, s =>
            (s.SourceOriginalName == "Machine No" && s.TargetOriginalName == "Machine ID")
            || (s.SourceOriginalName == "Machine ID" && s.TargetOriginalName == "Machine No"));
        Assert.Equal("pending", machSug.Status);
        Assert.True(machSug.SimilarityScore >= 0.65);

        // Original FieldsJson untouched
        var saved1 = await _db.FormRecords.AsNoTracking().FirstAsync(r => r.FileName == "form1.png");
        Assert.Equal(originalJson1, saved1.FieldsJson);
    }

    [Fact]
    public async Task AdminReview_ApproveModifyRejectAndRegisterWorkWithoutRecreatingRejected()
    {
        _db.FormRecords.AddRange(
            new FormRecord
            {
                FileName = "a.png",
                SourceType = "image",
                ProcessedAt = DateTime.UtcNow.AddMinutes(-5),
                FieldCount = 2,
                FieldsJson = JsonSerializer.Serialize(new List<FormField>
                {
                    new() { Name = "Machine ID", Value = "M-01", Labeled = true },
                    new() { Name = "Batch ID", Value = "B-10", Labeled = true }
                })
            },
            new FormRecord
            {
                FileName = "b.png",
                SourceType = "image",
                ProcessedAt = DateTime.UtcNow,
                FieldCount = 2,
                FieldsJson = JsonSerializer.Serialize(new List<FormField>
                {
                    new() { Name = "Machine No", Value = "M-02", Labeled = true },
                    new() { Name = "Oil Viscosity", Value = "46 cSt", Labeled = true }
                })
            });
        await _db.SaveChangesAsync();

        var svc = new FieldDiscoveryService(_db);
        var ctrl = new VariablesController(svc);

        var listOk = Assert.IsType<OkObjectResult>(await ctrl.List(CancellationToken.None));
        var dash = Assert.IsType<VariablesDashboardDto>(listOk.Value);

        // Batch ID vs Machine ID should NOT be suggested (different concept)
        Assert.DoesNotContain(dash.Suggestions, s =>
            (s.SourceOriginalName == "Batch ID" && s.TargetOriginalName == "Machine ID")
            || (s.SourceOriginalName == "Machine ID" && s.TargetOriginalName == "Batch ID"));

        var sug = Assert.Single(dash.Suggestions, s =>
            s.SourceOriginalName == "Machine No" || s.TargetOriginalName == "Machine No");

        // Reject first, re-run discovery -> must NOT recreate rejected suggestion
        await ctrl.ReviewMapping(sug.Id, new ReviewMappingRequest("reject", null), CancellationToken.None);
        var rediscoverOk = Assert.IsType<OkObjectResult>(await ctrl.Discover(CancellationToken.None));
        var afterReject = Assert.IsType<VariablesDashboardDto>(rediscoverOk.Value);
        Assert.Equal(0, afterReject.PendingSuggestions);
        Assert.Contains(afterReject.Suggestions, s => s.Id == sug.Id && s.Status == "rejected");

        // Now modify/approve via ReviewMapping on a fresh suggestion (e.g. Qty vs Quantity)
        _db.FormRecords.Add(new FormRecord
        {
            FileName = "c.png",
            SourceType = "image",
            ProcessedAt = DateTime.UtcNow.AddMinutes(1),
            FieldCount = 2,
            FieldsJson = JsonSerializer.Serialize(new List<FormField>
            {
                new() { Name = "Quantity", Value = "50", Labeled = true },
                new() { Name = "Qty", Value = "25", Labeled = true }
            })
        });
        await _db.SaveChangesAsync();

        var d2 = Assert.IsType<VariablesDashboardDto>(Assert.IsType<OkObjectResult>(await ctrl.Discover(CancellationToken.None)).Value);
        var qtySug = Assert.Single(d2.Suggestions, s => s.Status == "pending");
        var modOk = Assert.IsType<OkObjectResult>(await ctrl.ReviewMapping(qtySug.Id, new ReviewMappingRequest("modify", "Unit Quantity"), CancellationToken.None));
        var d3 = Assert.IsType<VariablesDashboardDto>(modOk.Value);
        Assert.Equal(1, d3.ApprovedMappings);
        Assert.Contains(d3.Variables, v => v.OriginalName == "Qty" && v.StandardizedName == "Unit Quantity" && v.Status == "registered");

        // Register brand-new unknown variable "Oil Viscosity" with description & type
        var oil = Assert.Single(d3.Variables, v => v.OriginalName == "Oil Viscosity");
        var updOk = Assert.IsType<OkObjectResult>(await ctrl.Update(oil.Id, new UpdateVariableRequest("Hydraulic Oil Viscosity", "Measured at 40C", "string"), CancellationToken.None));
        var d4 = Assert.IsType<VariablesDashboardDto>(updOk.Value);
        var updatedOil = Assert.Single(d4.Variables, v => v.Id == oil.Id);
        Assert.Equal("Hydraulic Oil Viscosity", updatedOil.StandardizedName);
        Assert.Equal("Measured at 40C", updatedOil.Description);
        Assert.Equal("registered", updatedOil.Status);
    }
}
