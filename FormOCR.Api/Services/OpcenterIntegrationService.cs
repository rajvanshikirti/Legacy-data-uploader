using System.Text.Json;
using FormOCR.Api.Data;
using FormOCR.Core;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace FormOCR.Api.Services;

public record OpcenterConnectionRequest(
    string Name,
    string? DataCategory,
    string BaseUrl,
    string? ResourcePath,
    string? WatermarkField,
    string? SourceIdField,
    string? AuthType,
    string? AuthHeaderOrClient,
    string? AuthSecret,
    bool IsEnabled,
    int SyncIntervalMinutes);

public record OpcenterPreviewFieldDto(
    string OriginalName,
    string? StandardizedName,
    string? SuggestedLegacyMatch,
    double? MatchScore,
    string Value);

public record OpcenterPreviewRecordDto(
    string ExternalRecordId,
    string? WatermarkValue,
    string ImportAction, // new | updated | duplicate
    List<string> Warnings,
    List<OpcenterPreviewFieldDto> Fields);

public record OpcenterPreviewResponseDto(
    int ConnectionId,
    string ConnectionName,
    bool Success,
    string? ErrorMessage,
    int RetrievedCount,
    int NewCount,
    int UpdatedCount,
    int DuplicateCount,
    List<string> DiscoveredFieldNames,
    List<OpcenterPreviewRecordDto> Records);

public record OpcenterWorkspaceDto(
    string OverallStatus, // Not Configured | Connected | Configured (Untested) | Error
    bool ReadOnlyEnforced,
    string StatusSummary,
    List<string> RequiredSetupChecklist,
    List<string> SupportedDataEntities,
    List<ExternalDataSourceDto> Connections,
    List<SyncJobLogDto> SyncHistory,
    VariablesDashboardDto VariableMappings);

public class OpcenterIntegrationService
{
    private readonly FormOcrDbContext _db;
    private readonly DataSyncService _sync;
    private readonly FieldDiscoveryService _discovery;
    private readonly OpcenterMesConnector _connector;
    private readonly IDataProtector _protector;

    public OpcenterIntegrationService(
        FormOcrDbContext db,
        DataSyncService sync,
        FieldDiscoveryService discovery,
        OpcenterMesConnector connector,
        IDataProtectionProvider dataProtection)
    {
        _db = db;
        _sync = sync;
        _discovery = discovery;
        _connector = connector;
        _protector = dataProtection.CreateProtector("FormOCR.ExternalDataSource.Secrets.v1");
    }

    public async Task<OpcenterWorkspaceDto> GetWorkspaceAsync(CancellationToken ct = default)
    {
        var allSources = await _sync.ListSourcesAsync(ct);
        var opSources = allSources.Where(s => s.SourceType == _connector.SourceType).ToList();
        var opIds = opSources.Select(s => s.Id).ToHashSet();

        var allHistory = await _sync.ListHistoryAsync(ct);
        var opHistory = allHistory.Where(h => opIds.Contains(h.DataSourceId)).ToList();

        var varDash = await _discovery.GetDashboardAsync(0, 0, ct);

        string overallStatus;
        string summary;
        if (opSources.Count == 0)
        {
            overallStatus = "Not Configured";
            summary = "No Siemens Opcenter / MES environment is configured yet. Read-only OData/REST connector is ready once authorized endpoint URL and credentials are supplied.";
        }
        else if (opSources.Any(s => s.ConnectionStatus == "connected"))
        {
            overallStatus = "Connected";
            summary = $"{opSources.Count(s => s.ConnectionStatus == "connected")} authorized Opcenter / MES read-only connection(s) verified.";
        }
        else if (opSources.Any(s => s.ConnectionStatus == "error"))
        {
            overallStatus = "Error";
            summary = "Opcenter / MES connection configured, but connectivity test failed. Check endpoint URL, network access, or credentials.";
        }
        else
        {
            overallStatus = "Not Configured";
            summary = "Opcenter / MES profile saved, awaiting endpoint verification via Test Connection.";
        }

        List<string> checklist =
        [
            "Opcenter product & version (e.g., Opcenter Execution Discrete, Process, or Foundation) and documented OData v4 / REST API base URL.",
            "Authorized read-only service account, Bearer token, API key, or OAuth2 client credentials (TokenUrl|ClientId + Client Secret).",
            "Approved network access (VPN/intranet firewall) and trusted HTTPS/TLS certificate.",
            "Least-privilege read-only permissions on target entities (e.g., ProductionOrders, Operations, Equipment, QualityEvents) — no write-back scopes.",
            "Incremental watermark field (e.g., LastUpdatedOn / ModifiedAt) and unique external record ID field (e.g., NId / OrderId)."
        ];

        List<string> entities =
        [
            "Production Orders",
            "Operations & Routings",
            "Work Centers",
            "Equipment / Machine Info",
            "Production Status & Events",
            "Quality Events & Inspections",
            "Material / Batch Traceability"
        ];

        return new OpcenterWorkspaceDto(
            overallStatus,
            ReadOnlyEnforced: true,
            summary,
            checklist,
            entities,
            opSources,
            opHistory,
            varDash);
    }

    public Task<ExternalDataSourceDto> CreateConnectionAsync(OpcenterConnectionRequest req, CancellationToken ct = default) =>
        _sync.CreateSourceAsync(ToUpsert(req), ct);

    public Task<ExternalDataSourceDto?> UpdateConnectionAsync(int id, OpcenterConnectionRequest req, CancellationToken ct = default) =>
        _sync.UpdateSourceAsync(id, ToUpsert(req), ct);

    public Task<(ExternalDataSourceDto Source, ConnectorTestResult Result)?> TestConnectionAsync(int id, CancellationToken ct = default) =>
        _sync.TestConnectionAsync(id, ct);

    public async Task<OpcenterPreviewResponseDto?> PreviewImportAsync(int id, CancellationToken ct = default)
    {
        var source = await _db.ExternalDataSources.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == id && s.SourceType == _connector.SourceType, ct);
        if (source is null) return null;

        var resolved = Resolve(source);
        var fetch = await _connector.FetchIncrementalAsync(resolved, source.LastWatermark, ct);
        if (!fetch.Success)
        {
            return new OpcenterPreviewResponseDto(
                source.Id, source.Name, false,
                Redact(fetch.ErrorMessage ?? "Failed to retrieve records from Opcenter.", resolved.DecryptedSecret),
                0, 0, 0, 0, [], []);
        }

        var syncSourceType = $"sync:{_connector.SourceType}";
        var prefix = $"{source.Name}::";
        var existingSynced = await _db.FormRecords.AsNoTracking()
            .Where(r => r.SourceType == syncSourceType && r.FileName.StartsWith(prefix))
            .ToListAsync(ct);

        var existingNames = existingSynced.Select(r => r.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var existingHashes = existingSynced
            .Select(r => IntegrationService.ComputePayloadHash(syncSourceType, TryParseFields(r.FieldsJson)))
            .ToHashSet(StringComparer.Ordinal);

        await _discovery.SyncAsync(ct);
        var knownVars = await _db.DiscoveredVariables.AsNoTracking().ToListAsync(ct);
        var varByKey = knownVars.ToDictionary(v => v.NormalizedKey, StringComparer.Ordinal);

        var previewRecords = new List<OpcenterPreviewRecordDto>();
        var discoveredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int newCount = 0, updatedCount = 0, dupCount = 0;

        foreach (var item in fetch.Records)
        {
            var formFields = item.Fields.Select(kv => new FormField
            {
                Name = kv.Key.Trim(),
                Value = kv.Value.Trim(),
                Confidence = null,
                Page = 1,
                Labeled = true
            }).ToList();

            var hash = IntegrationService.ComputePayloadHash(syncSourceType, formFields);
            var keyName = $"{prefix}{item.ExternalRecordId}";
            string action;
            if (existingHashes.Contains(hash))
            {
                action = "duplicate";
                dupCount++;
            }
            else if (existingNames.Contains(keyName))
            {
                action = "updated";
                updatedCount++;
            }
            else
            {
                action = "new";
                newCount++;
            }

            var warnings = new List<string>();
            if (formFields.Count == 0) warnings.Add("Record contains no fields.");

            var mappedFields = new List<OpcenterPreviewFieldDto>();
            foreach (var kv in item.Fields)
            {
                discoveredNames.Add(kv.Key);
                if (string.IsNullOrWhiteSpace(kv.Value))
                    warnings.Add($"Missing value for '{kv.Key}'.");

                var clean = FieldDiscoveryService.CleanVariableName(kv.Key);
                var normKey = FieldDiscoveryService.NormalizeKey(clean);

                string? stdName = null;
                string? suggestedMatch = null;
                double? score = null;

                if (varByKey.TryGetValue(normKey, out var existingVar))
                {
                    stdName = existingVar.StandardizedName;
                }
                else
                {
                    // Check for close legacy variable match without auto-merging
                    foreach (var lv in knownVars)
                    {
                        var (s, _) = FieldDiscoveryService.ComputeSimilarity(clean, lv.OriginalName);
                        if (s >= 0.65 && (!score.HasValue || s > score.Value))
                        {
                            score = Math.Round(s, 2);
                            suggestedMatch = lv.StandardizedName ?? lv.OriginalName;
                        }
                    }
                }

                mappedFields.Add(new OpcenterPreviewFieldDto(kv.Key, stdName, suggestedMatch, score, kv.Value));
            }

            previewRecords.Add(new OpcenterPreviewRecordDto(
                item.ExternalRecordId,
                item.WatermarkValue,
                action,
                warnings,
                mappedFields));
        }

        return new OpcenterPreviewResponseDto(
            source.Id,
            source.Name,
            true,
            null,
            fetch.Records.Count,
            newCount,
            updatedCount,
            dupCount,
            discoveredNames.OrderBy(x => x).ToList(),
            previewRecords);
    }

    public async Task<SyncJobLogDto?> CommitImportAsync(
        int id,
        List<string>? selectedExternalIds,
        CancellationToken ct = default)
    {
        var source = await _db.ExternalDataSources
            .FirstOrDefaultAsync(s => s.Id == id && s.SourceType == _connector.SourceType, ct);
        if (source is null) return null;

        var now = DateTime.UtcNow;
        var job = new SyncJobLog
        {
            DataSourceId = source.Id,
            SourceName = source.Name,
            TriggerType = "manual",
            Status = "failed",
            StartedAt = now,
            WatermarkBefore = source.LastWatermark
        };

        var resolved = Resolve(source);
        ConnectorFetchResult fetch;
        try
        {
            fetch = await _connector.FetchIncrementalAsync(resolved, source.LastWatermark, ct);
        }
        catch (Exception ex)
        {
            fetch = new ConnectorFetchResult(false, [], source.LastWatermark, ex.Message);
        }

        if (!fetch.Success)
        {
            var err = Redact(fetch.ErrorMessage ?? "Opcenter import failed.", resolved.DecryptedSecret);
            job.ErrorMessage = err;
            job.CompletedAt = DateTime.UtcNow;
            source.ConnectionStatus = "error";
            source.StatusMessage = err;
            _db.SyncJobLogs.Add(job);
            await _db.SaveChangesAsync(ct);
            return ToJobDto(job);
        }

        var selectedSet = selectedExternalIds is { Count: > 0 }
            ? selectedExternalIds.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

        var itemsToProcess = selectedSet is null
            ? fetch.Records
            : fetch.Records.Where(r => selectedSet.Contains(r.ExternalRecordId)).ToList();

        job.RecordsRetrieved = itemsToProcess.Count;
        var syncSourceType = $"sync:{_connector.SourceType}";
        var prefix = $"{source.Name}::";

        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        try
        {
            var existingSynced = await _db.FormRecords
                .Where(r => r.SourceType == syncSourceType && r.FileName.StartsWith(prefix))
                .ToListAsync(ct);

            var byKeyName = existingSynced.ToDictionary(r => r.FileName, StringComparer.OrdinalIgnoreCase);
            var existingHashes = existingSynced
                .Select(r => IntegrationService.ComputePayloadHash(syncSourceType, TryParseFields(r.FieldsJson)))
                .ToHashSet(StringComparer.Ordinal);

            foreach (var item in itemsToProcess)
            {
                if (item.Fields.Count == 0)
                {
                    job.FailedRecords++;
                    continue;
                }

                var fields = item.Fields.Select(kv => new FormField
                {
                    Name = kv.Key.Trim(),
                    Value = kv.Value.Trim(),
                    Confidence = null,
                    Page = 1,
                    Labeled = true
                }).ToList();

                var hash = IntegrationService.ComputePayloadHash(syncSourceType, fields);
                var recordKey = $"{prefix}{item.ExternalRecordId}";

                if (existingHashes.Contains(hash))
                {
                    job.DuplicatesSkipped++;
                    continue;
                }

                var json = JsonSerializer.Serialize(fields);
                if (byKeyName.TryGetValue(recordKey, out var existing))
                {
                    existing.FieldsJson = json;
                    existing.FieldCount = fields.Count;
                    existing.ProcessedAt = DateTime.UtcNow;
                    existingHashes.Add(hash);
                    job.RecordsUpdated++;
                }
                else
                {
                    var created = new FormRecord
                    {
                        FileName = recordKey,
                        SourceType = syncSourceType,
                        ProcessedAt = DateTime.UtcNow,
                        FieldCount = fields.Count,
                        AverageConfidence = null,
                        FieldsJson = json
                    };
                    _db.FormRecords.Add(created);
                    byKeyName[recordKey] = created;
                    existingHashes.Add(hash);
                    job.RecordsInserted++;
                }
            }

            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(ct);
            job.ErrorMessage = Redact(ex.Message, resolved.DecryptedSecret);
            job.CompletedAt = DateTime.UtcNow;
            _db.SyncJobLogs.Add(job);
            await _db.SaveChangesAsync(ct);
            return ToJobDto(job);
        }

        if (job.RecordsInserted > 0 || job.RecordsUpdated > 0)
            await _discovery.SyncAsync(ct);

        var doneAt = DateTime.UtcNow;
        job.Status = job.FailedRecords > 0 ? "partial" : "completed";
        job.CompletedAt = doneAt;
        // Advance watermark only when importing all retrieved items (not partial subset selection)
        job.WatermarkAfter = selectedSet is null ? (fetch.NewWatermark ?? source.LastWatermark) : source.LastWatermark;

        source.LastWatermark = job.WatermarkAfter;
        source.LastSuccessfulSyncAt = doneAt;
        source.ConnectionStatus = "connected";
        source.StatusMessage = $"Imported {job.RecordsInserted} new, {job.RecordsUpdated} updated, {job.DuplicatesSkipped} duplicate(s) skipped.";
        if (source.IsEnabled && source.SyncIntervalMinutes > 0)
            source.NextScheduledSyncAt = doneAt.AddMinutes(source.SyncIntervalMinutes);

        _db.SyncJobLogs.Add(job);
        await _db.SaveChangesAsync(ct);
        return ToJobDto(job);
    }

    public Task<SyncJobLogDto?> RetryJobAsync(int jobId, CancellationToken ct = default) =>
        _sync.RetryJobAsync(jobId, ct);

    private UpsertDataSourceRequest ToUpsert(OpcenterConnectionRequest r) => new(
        r.Name,
        _connector.SourceType,
        r.DataCategory ?? "production",
        r.BaseUrl,
        r.ResourcePath,
        r.WatermarkField,
        r.SourceIdField,
        r.AuthType ?? "none",
        r.AuthHeaderOrClient,
        r.AuthSecret,
        r.IsEnabled,
        r.SyncIntervalMinutes);

    private ResolvedSourceConnection Resolve(ExternalDataSource s)
    {
        string? secret = null;
        if (!string.IsNullOrWhiteSpace(s.AuthSecretProtected))
        {
            try { secret = _protector.Unprotect(s.AuthSecretProtected); }
            catch { secret = null; }
        }
        return new ResolvedSourceConnection(
            s.Id, s.Name, s.SourceType, s.DataCategory, s.ConnectionTarget,
            s.QueryOrEndpoint, s.WatermarkField, s.SourceIdField, s.AuthType, s.AuthHeaderName, secret);
    }

    private static string Redact(string msg, string? secret) =>
        !string.IsNullOrEmpty(secret) && !string.IsNullOrEmpty(msg)
            ? msg.Replace(secret, "***REDACTED***", StringComparison.Ordinal)
            : msg;

    private static SyncJobLogDto ToJobDto(SyncJobLog j) => new(
        j.Id, j.DataSourceId, j.SourceName, j.TriggerType, j.Status, j.StartedAt, j.CompletedAt,
        j.RecordsRetrieved, j.RecordsInserted, j.RecordsUpdated, j.DuplicatesSkipped, j.FailedRecords,
        j.WatermarkBefore, j.WatermarkAfter, j.ErrorMessage);

    private static List<FormField> TryParseFields(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<FormField>>(json) ?? []; }
        catch (JsonException) { return []; }
    }
}
