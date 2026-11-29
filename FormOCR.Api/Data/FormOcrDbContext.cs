using Microsoft.EntityFrameworkCore;

namespace FormOCR.Api.Data;

// One saved, human-confirmed form. Fields are stored as a JSON array because
// different form types have different fields.
public class FormRecord
{
    public int Id { get; set; }
    public string FileName { get; set; } = "";
    public string SourceType { get; set; } = "";
    public DateTime ProcessedAt { get; set; }
    public int FieldCount { get; set; }
    public double? AverageConfidence { get; set; }
    public string FieldsJson { get; set; } = "[]";
}

public class FormOcrDbContext(DbContextOptions<FormOcrDbContext> options) : DbContext(options)
{
    public DbSet<FormRecord> FormRecords => Set<FormRecord>();

    protected override void OnModelCreating(ModelBuilder b) =>
        b.Entity<FormRecord>().HasIndex(r => r.ProcessedAt);
}

/*
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace FormOCR.Api.Data
{
    public class FormOcrDbContext
    {
        
    }
}
*/