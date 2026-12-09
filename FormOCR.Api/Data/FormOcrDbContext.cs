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

public class DiscoveredVariable
{
    public int Id { get; set; }
    public string OriginalName { get; set; } = "";
    public string NormalizedKey { get; set; } = "";
    public string? StandardizedName { get; set; }
    public string Description { get; set; } = "";
    public string DataType { get; set; } = "string";
    public string Status { get; set; } = "new";
    public DateTime FirstSeenAt { get; set; }
    public DateTime LastSeenAt { get; set; }
    public int OccurrenceCount { get; set; }
    public int FormCount { get; set; }
    public string SampleValuesJson { get; set; } = "[]";
    public string SourceFormIdsJson { get; set; } = "[]";
}

public class FieldMappingSuggestion
{
    public int Id { get; set; }
    public int SourceVariableId { get; set; }
    public int? TargetVariableId { get; set; }
    public string SuggestedStandardName { get; set; } = "";
    public string Reason { get; set; } = "";
    public double SimilarityScore { get; set; }
    public string Status { get; set; } = "pending";
    public DateTime CreatedAt { get; set; }
    public DateTime? ReviewedAt { get; set; }
}

public class IntegrationFieldRule
{
    public int Id { get; set; }
    public int VariableId { get; set; }
    public string? TargetFieldName { get; set; }
    public bool IsRequired { get; set; }
    public bool ApprovedForIntegration { get; set; } = true;
    public DateTime UpdatedAt { get; set; }
}

public class IntegrationLog
{
    public int Id { get; set; }
    public int FormId { get; set; }
    public string FileName { get; set; } = "";
    public string SourceType { get; set; } = "";
    public string PayloadHash { get; set; } = "";
    public string Status { get; set; } = "pending";
    public string TargetSystem { get; set; } = "";
    public int MappedFieldCount { get; set; }
    public int UnmappedFieldCount { get; set; }
    public string PayloadSnapshotJson { get; set; } = "{}";
    public string? ErrorMessage { get; set; }
    public DateTime AttemptedAt { get; set; }
    public DateTime? IntegratedAt { get; set; }
}

public class ReportRecord
{
    public int Id { get; set; }
    public string ReportName { get; set; } = "";
    public string ReportType { get; set; } = "";
    public string Format { get; set; } = "";
    public string Status { get; set; } = "completed";
    public string AppliedFiltersJson { get; set; } = "{}";
    public string IncludedSectionsJson { get; set; } = "[]";
    public int RecordCount { get; set; }
    public string? FilePath { get; set; }
    public long FileSizeBytes { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTime GeneratedAt { get; set; }
}

public class PredictionRecord
{
    public int Id { get; set; }
    public string Machine { get; set; } = "";
    public string PredictionType { get; set; } = ""; // "breakdown_risk" | "downtime_forecast"
    public string ModelName { get; set; } = "";
    public string ModelVersion { get; set; } = "";
    public string PredictionPeriod { get; set; } = "";
    public DateTime PredictedAt { get; set; }
    public DateTime TargetPeriodStart { get; set; }
    public DateTime TargetPeriodEnd { get; set; }
    public double PredictedValue { get; set; }
    public string RiskLevel { get; set; } = "";
    public string UncertaintyNote { get; set; } = "";
    public string ContributingFactorsJson { get; set; } = "[]";
    public string EvaluationMetricsJson { get; set; } = "{}";
    public string SourceFormIdsJson { get; set; } = "[]";
    public string? ActualOutcome { get; set; }
    public string? ActualOutcomeNotes { get; set; }
    public DateTime? OutcomeRecordedAt { get; set; }
}

public class ExternalDataSource
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string SourceType { get; set; } = ""; // csv_excel | rest_api | sqlite | mes | erp | scada | opc_ua | sql_server
    public string DataCategory { get; set; } = "production";
    public string ConnectionTarget { get; set; } = "";
    public string? QueryOrEndpoint { get; set; }
    public string? WatermarkField { get; set; }
    public string? SourceIdField { get; set; }
    public string AuthType { get; set; } = "none"; // none | bearer | api_key | basic
    public string? AuthHeaderName { get; set; }
    public string? AuthSecretProtected { get; set; }
    public bool IsEnabled { get; set; } = true;
    public int SyncIntervalMinutes { get; set; }
    public string ConnectionStatus { get; set; } = "untested";
    public string StatusMessage { get; set; } = "";
    public DateTime? LastTestedAt { get; set; }
    public DateTime? LastSuccessfulSyncAt { get; set; }
    public string? LastWatermark { get; set; }
    public DateTime? NextScheduledSyncAt { get; set; }
    public DateTime CreatedAt { get; set; }
}

public class SyncJobLog
{
    public int Id { get; set; }
    public int DataSourceId { get; set; }
    public string SourceName { get; set; } = "";
    public string TriggerType { get; set; } = "manual"; // manual | scheduled | retry
    public string Status { get; set; } = "completed"; // completed | partial | failed
    public DateTime StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public int RecordsRetrieved { get; set; }
    public int RecordsInserted { get; set; }
    public int RecordsUpdated { get; set; }
    public int DuplicatesSkipped { get; set; }
    public int FailedRecords { get; set; }
    public string? WatermarkBefore { get; set; }
    public string? WatermarkAfter { get; set; }
    public string? ErrorMessage { get; set; }
}

public class FormOcrDbContext(DbContextOptions<FormOcrDbContext> options) : DbContext(options)
{
    public DbSet<FormRecord> FormRecords => Set<FormRecord>();
    public DbSet<DiscoveredVariable> DiscoveredVariables => Set<DiscoveredVariable>();
    public DbSet<FieldMappingSuggestion> FieldMappingSuggestions => Set<FieldMappingSuggestion>();
    public DbSet<IntegrationFieldRule> IntegrationFieldRules => Set<IntegrationFieldRule>();
    public DbSet<IntegrationLog> IntegrationLogs => Set<IntegrationLog>();
    public DbSet<ReportRecord> ReportRecords => Set<ReportRecord>();
    public DbSet<PredictionRecord> PredictionRecords => Set<PredictionRecord>();
    public DbSet<ExternalDataSource> ExternalDataSources => Set<ExternalDataSource>();
    public DbSet<SyncJobLog> SyncJobLogs => Set<SyncJobLog>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<FormRecord>().HasIndex(r => r.ProcessedAt);

        b.Entity<DiscoveredVariable>(e =>
        {
            e.HasIndex(v => v.NormalizedKey).IsUnique();
            e.HasIndex(v => v.Status);
        });

        b.Entity<FieldMappingSuggestion>(e =>
        {
            e.HasIndex(m => new { m.SourceVariableId, m.Status });
            e.HasOne<DiscoveredVariable>()
                .WithMany()
                .HasForeignKey(m => m.SourceVariableId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne<DiscoveredVariable>()
                .WithMany()
                .HasForeignKey(m => m.TargetVariableId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        b.Entity<IntegrationFieldRule>(e =>
        {
            e.HasIndex(r => r.VariableId).IsUnique();
            e.HasOne<DiscoveredVariable>()
                .WithMany()
                .HasForeignKey(r => r.VariableId)
                .OnDelete(DeleteBehavior.Cascade);
        });

            b.Entity<IntegrationLog>(e =>
        {
            e.HasIndex(l => l.FormId);
            e.HasIndex(l => new { l.Status, l.AttemptedAt });
            e.HasIndex(l => l.PayloadHash);
            e.HasOne<FormRecord>()
                .WithMany()
                .HasForeignKey(l => l.FormId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ReportRecord>(e =>
        {
            e.HasIndex(r => r.GeneratedAt);
            e.HasIndex(r => r.Status);
        });

        b.Entity<PredictionRecord>(e =>
        {
            e.HasIndex(p => p.PredictedAt);
            e.HasIndex(p => new { p.Machine, p.PredictionType });
        });

        b.Entity<ExternalDataSource>(e =>
        {
            e.HasIndex(s => s.Name).IsUnique();
            e.HasIndex(s => new { s.IsEnabled, s.NextScheduledSyncAt });
        });

        b.Entity<SyncJobLog>(e =>
        {
            e.HasIndex(l => l.DataSourceId);
            e.HasIndex(l => l.StartedAt);
            e.HasOne<ExternalDataSource>()
                .WithMany()
                .HasForeignKey(l => l.DataSourceId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }

    // Ensures new registry/mapping/integration tables exist even on pre-existing SQLite databases
    // where Database.EnsureCreated() is a no-op.
    public void EnsureRegistryTables()
    {
        Database.ExecuteSqlRaw("""
            CREATE TABLE IF NOT EXISTS "DiscoveredVariables" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_DiscoveredVariables" PRIMARY KEY AUTOINCREMENT,
                "OriginalName" TEXT NOT NULL,
                "NormalizedKey" TEXT NOT NULL,
                "StandardizedName" TEXT NULL,
                "Description" TEXT NOT NULL,
                "DataType" TEXT NOT NULL,
                "Status" TEXT NOT NULL,
                "FirstSeenAt" TEXT NOT NULL,
                "LastSeenAt" TEXT NOT NULL,
                "OccurrenceCount" INTEGER NOT NULL,
                "FormCount" INTEGER NOT NULL,
                "SampleValuesJson" TEXT NOT NULL,
                "SourceFormIdsJson" TEXT NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_DiscoveredVariables_NormalizedKey" ON "DiscoveredVariables" ("NormalizedKey");
            CREATE INDEX IF NOT EXISTS "IX_DiscoveredVariables_Status" ON "DiscoveredVariables" ("Status");
            CREATE TABLE IF NOT EXISTS "FieldMappingSuggestions" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_FieldMappingSuggestions" PRIMARY KEY AUTOINCREMENT,
                "SourceVariableId" INTEGER NOT NULL,
                "TargetVariableId" INTEGER NULL,
                "SuggestedStandardName" TEXT NOT NULL,
                "Reason" TEXT NOT NULL,
                "SimilarityScore" REAL NOT NULL,
                "Status" TEXT NOT NULL,
                "CreatedAt" TEXT NOT NULL,
                "ReviewedAt" TEXT NULL,
                CONSTRAINT "FK_FieldMappingSuggestions_DiscoveredVariables_SourceVariableId" FOREIGN KEY ("SourceVariableId") REFERENCES "DiscoveredVariables" ("Id") ON DELETE CASCADE,
                CONSTRAINT "FK_FieldMappingSuggestions_DiscoveredVariables_TargetVariableId" FOREIGN KEY ("TargetVariableId") REFERENCES "DiscoveredVariables" ("Id") ON DELETE SET NULL
            );
            CREATE INDEX IF NOT EXISTS "IX_FieldMappingSuggestions_SourceVariableId_Status" ON "FieldMappingSuggestions" ("SourceVariableId", "Status");
            CREATE TABLE IF NOT EXISTS "IntegrationFieldRules" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_IntegrationFieldRules" PRIMARY KEY AUTOINCREMENT,
                "VariableId" INTEGER NOT NULL,
                "TargetFieldName" TEXT NULL,
                "IsRequired" INTEGER NOT NULL DEFAULT 0,
                "ApprovedForIntegration" INTEGER NOT NULL DEFAULT 1,
                "UpdatedAt" TEXT NOT NULL,
                CONSTRAINT "FK_IntegrationFieldRules_DiscoveredVariables_VariableId" FOREIGN KEY ("VariableId") REFERENCES "DiscoveredVariables" ("Id") ON DELETE CASCADE
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_IntegrationFieldRules_VariableId" ON "IntegrationFieldRules" ("VariableId");
            CREATE TABLE IF NOT EXISTS "IntegrationLogs" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_IntegrationLogs" PRIMARY KEY AUTOINCREMENT,
                "FormId" INTEGER NOT NULL,
                "FileName" TEXT NOT NULL,
                "SourceType" TEXT NOT NULL,
                "PayloadHash" TEXT NOT NULL,
                "Status" TEXT NOT NULL,
                "TargetSystem" TEXT NOT NULL,
                "MappedFieldCount" INTEGER NOT NULL,
                "UnmappedFieldCount" INTEGER NOT NULL,
                "PayloadSnapshotJson" TEXT NOT NULL,
                "ErrorMessage" TEXT NULL,
                "AttemptedAt" TEXT NOT NULL,
                "IntegratedAt" TEXT NULL,
                CONSTRAINT "FK_IntegrationLogs_FormRecords_FormId" FOREIGN KEY ("FormId") REFERENCES "FormRecords" ("Id") ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS "IX_IntegrationLogs_FormId" ON "IntegrationLogs" ("FormId");
            CREATE INDEX IF NOT EXISTS "IX_IntegrationLogs_Status_AttemptedAt" ON "IntegrationLogs" ("Status", "AttemptedAt");
            CREATE INDEX IF NOT EXISTS "IX_IntegrationLogs_PayloadHash" ON "IntegrationLogs" ("PayloadHash");
            CREATE TABLE IF NOT EXISTS "ReportRecords" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_ReportRecords" PRIMARY KEY AUTOINCREMENT,
                "ReportName" TEXT NOT NULL,
                "ReportType" TEXT NOT NULL,
                "Format" TEXT NOT NULL,
                "Status" TEXT NOT NULL,
                "AppliedFiltersJson" TEXT NOT NULL,
                "IncludedSectionsJson" TEXT NOT NULL,
                "RecordCount" INTEGER NOT NULL,
                "FilePath" TEXT NULL,
                "FileSizeBytes" INTEGER NOT NULL DEFAULT 0,
                "ErrorMessage" TEXT NULL,
                "GeneratedAt" TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS "IX_ReportRecords_GeneratedAt" ON "ReportRecords" ("GeneratedAt");
            CREATE INDEX IF NOT EXISTS "IX_ReportRecords_Status" ON "ReportRecords" ("Status");
            CREATE TABLE IF NOT EXISTS "PredictionRecords" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_PredictionRecords" PRIMARY KEY AUTOINCREMENT,
                "Machine" TEXT NOT NULL,
                "PredictionType" TEXT NOT NULL,
                "ModelName" TEXT NOT NULL,
                "ModelVersion" TEXT NOT NULL,
                "PredictionPeriod" TEXT NOT NULL,
                "PredictedAt" TEXT NOT NULL,
                "TargetPeriodStart" TEXT NOT NULL,
                "TargetPeriodEnd" TEXT NOT NULL,
                "PredictedValue" REAL NOT NULL,
                "RiskLevel" TEXT NOT NULL,
                "UncertaintyNote" TEXT NOT NULL,
                "ContributingFactorsJson" TEXT NOT NULL,
                "EvaluationMetricsJson" TEXT NOT NULL,
                "SourceFormIdsJson" TEXT NOT NULL,
                "ActualOutcome" TEXT NULL,
                "ActualOutcomeNotes" TEXT NULL,
                "OutcomeRecordedAt" TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS "IX_PredictionRecords_PredictedAt" ON "PredictionRecords" ("PredictedAt");
            CREATE INDEX IF NOT EXISTS "IX_PredictionRecords_Machine_PredictionType" ON "PredictionRecords" ("Machine", "PredictionType");
            CREATE TABLE IF NOT EXISTS "ExternalDataSources" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_ExternalDataSources" PRIMARY KEY AUTOINCREMENT,
                "Name" TEXT NOT NULL,
                "SourceType" TEXT NOT NULL,
                "DataCategory" TEXT NOT NULL,
                "ConnectionTarget" TEXT NOT NULL,
                "QueryOrEndpoint" TEXT NULL,
                "WatermarkField" TEXT NULL,
                "SourceIdField" TEXT NULL,
                "AuthType" TEXT NOT NULL,
                "AuthHeaderName" TEXT NULL,
                "AuthSecretProtected" TEXT NULL,
                "IsEnabled" INTEGER NOT NULL DEFAULT 1,
                "SyncIntervalMinutes" INTEGER NOT NULL DEFAULT 0,
                "ConnectionStatus" TEXT NOT NULL,
                "StatusMessage" TEXT NOT NULL,
                "LastTestedAt" TEXT NULL,
                "LastSuccessfulSyncAt" TEXT NULL,
                "LastWatermark" TEXT NULL,
                "NextScheduledSyncAt" TEXT NULL,
                "CreatedAt" TEXT NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_ExternalDataSources_Name" ON "ExternalDataSources" ("Name");
            CREATE INDEX IF NOT EXISTS "IX_ExternalDataSources_IsEnabled_NextScheduledSyncAt" ON "ExternalDataSources" ("IsEnabled", "NextScheduledSyncAt");
            CREATE TABLE IF NOT EXISTS "SyncJobLogs" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_SyncJobLogs" PRIMARY KEY AUTOINCREMENT,
                "DataSourceId" INTEGER NOT NULL,
                "SourceName" TEXT NOT NULL,
                "TriggerType" TEXT NOT NULL,
                "Status" TEXT NOT NULL,
                "StartedAt" TEXT NOT NULL,
                "CompletedAt" TEXT NULL,
                "RecordsRetrieved" INTEGER NOT NULL,
                "RecordsInserted" INTEGER NOT NULL,
                "RecordsUpdated" INTEGER NOT NULL,
                "DuplicatesSkipped" INTEGER NOT NULL,
                "FailedRecords" INTEGER NOT NULL,
                "WatermarkBefore" TEXT NULL,
                "WatermarkAfter" TEXT NULL,
                "ErrorMessage" TEXT NULL,
                CONSTRAINT "FK_SyncJobLogs_ExternalDataSources_DataSourceId" FOREIGN KEY ("DataSourceId") REFERENCES "ExternalDataSources" ("Id") ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS "IX_SyncJobLogs_DataSourceId" ON "SyncJobLogs" ("DataSourceId");
            CREATE INDEX IF NOT EXISTS "IX_SyncJobLogs_StartedAt" ON "SyncJobLogs" ("StartedAt");
            """);
    }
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