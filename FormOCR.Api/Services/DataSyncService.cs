using System.Text.Json;
using FormOCR.Api.Data;
using FormOCR.Core;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace FormOCR.Api.Services;

public record UpsertDataSourceRequest(
    string Name,
    string SourceType,
    string? DataCategory,
    string ConnectionTarget,
    string? QueryOrEndpoint,
    string? WatermarkField,
    string? SourceIdField,
    string? AuthType,
    string? AuthHeaderName,
    string? AuthSecret,
    bool IsEnabled,
    int SyncIntervalMinutes);

public record ExternalDataSourceDto(
    int Id,
    string Name,
    string SourceType,
    string DataCategory,
    string ConnectionTarget,
    string? QueryOrEndpoint,
    string? WatermarkField,
    string? SourceIdField,
    string AuthType,
    string? AuthHeaderName,
    bool HasSecret,
    string MaskedSecret,
    bool IsEnabled,
    int SyncIntervalMinutes,
    string ConnectionStatus,
    string StatusMessage,
    DateTime? LastTestedAt,
    DateTime? LastSuccessfulSyncAt,
    string? LastWatermark,
    DateTime? NextScheduledSyncAt,
    DateTime CreatedAt);

public record SyncJobLogDto(
    int Id,
    int DataSourceId,
    string SourceName,
    string TriggerType,
    string Status,
    DateTime StartedAt,
    DateTime? CompletedAt,
    int RecordsRetrieved,
    int RecordsInserted,
    int RecordsUpdated,
    int DuplicatesSkipped,
    int FailedRecords,
    string? WatermarkBefore,
    string? WatermarkAfter,
    string? ErrorMessage);

public class DataSyncService
{
    private readonly FormOcrDbContext _db;
    private readonly FieldDiscoveryService _discovery;
    private readonly IDataProtector _protector;
    private readonly Dictionary<string, IDataSourceConnector> _connectors;

    public DataSyncService(
        FormOcrDbContext db,
        FieldDiscoveryService discovery,
        IDataProtectionProvider dataProtection,
        IEnumerable<IDataSourceConnector> connectors)
    {
        _db = db;
        _discovery = discovery;
        _protector = dataProtection.CreateProtector("FormOCR.ExternalDataSource.Secrets.v1");
        _connectors = connectors.ToDictionary(c => c.SourceType, StringComparer.OrdinalIgnoreCase);
    }

    public List<ConnectorCapabilityDto> ListCapabilities() =>
        _connectors.Values
            .Select(c => c.Describe())
            .OrderByDescending(c => c.IsAvailableInEnvironment)
            .ThenBy(c => c.DisplayName)
            .ToList();

    public async Task<List<ExternalDataSourceDto>> ListSourcesAsync(CancellationToken ct = default)
    {
        var list = await _db.ExternalDataSources.AsNoTracking()
            .OrderBy(s => s.Name)
            .ToListAsync(ct);
        return list.Select(ToDto).ToList();
    }

    public async Task<ExternalDataSourceDto> CreateSourceAsync(UpsertDataSourceRequest req, CancellationToken ct = default)
    {
        ValidateSourceRequest(req);
        var name = req.Name.Trim();
        if (await _db.ExternalDataSources.AnyAsync(s => s.Name.ToLower() == name.ToLower(), ct))
            throw new ArgumentException($"A data source named '{name}' already exists.");

        var now = DateTime.UtcNow;
        var entity = new ExternalDataSource
        {
            Name = name,
            SourceType = req.SourceType.Trim().ToLowerInvariant(),
            DataCategory = string.IsNullOrWhiteSpace(req.DataCategory) ? "production" : req.DataCategory.Trim().ToLowerInvariant(),
            ConnectionTarget = req.ConnectionTarget.Trim(),
            QueryOrEndpoint = string.IsNullOrWhiteSpace(req.QueryOrEndpoint) ? null : req.QueryOrEndpoint.Trim(),
            WatermarkField = string.IsNullOrWhiteSpace(req.WatermarkField) ? null : req.WatermarkField.Trim(),
            SourceIdField = string.IsNullOrWhiteSpace(req.SourceIdField) ? null : req.SourceIdField.Trim(),
            AuthType = string.IsNullOrWhiteSpace(req.AuthType) ? "none" : req.AuthType.Trim().ToLowerInvariant(),
            AuthHeaderName = string.IsNullOrWhiteSpace(req.AuthHeaderName) ? null : req.AuthHeaderName.Trim(),
            AuthSecretProtected = string.IsNullOrWhiteSpace(req.AuthSecret) ? null : _protector.Protect(req.AuthSecret),
            IsEnabled = req.IsEnabled,
            SyncIntervalMinutes = Math.Max(0, req.SyncIntervalMinutes),
            ConnectionStatus = "untested",
            StatusMessage = "Not tested yet.",
            NextScheduledSyncAt = req.IsEnabled && req.SyncIntervalMinutes > 0 ? now.AddMinutes(req.SyncIntervalMinutes) : null,
            CreatedAt = now
        };

        _db.ExternalDataSources.Add(entity);
        await _db.SaveChangesAsync(ct);
        return ToDto(entity);
    }

    public async Task<ExternalDataSourceDto?> UpdateSourceAsync(int id, UpsertDataSourceRequest req, CancellationToken ct = default)
    {
        ValidateSourceRequest(req);
        var entity = await _db.ExternalDataSources.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (entity is null) return null;

        var name = req.Name.Trim();
        if (await _db.ExternalDataSources.AnyAsync(s => s.Id != id && s.Name.ToLower() == name.ToLower(), ct))
            throw new ArgumentException($"A data source named '{name}' already exists.");

        entity.Name = name;
        entity.SourceType = req.SourceType.Trim().ToLowerInvariant();
        entity.DataCategory = string.IsNullOrWhiteSpace(req.DataCategory) ? "production" : req.DataCategory.Trim().ToLowerInvariant();
        entity.ConnectionTarget = req.ConnectionTarget.Trim();
        entity.QueryOrEndpoint = string.IsNullOrWhiteSpace(req.QueryOrEndpoint) ? null : req.QueryOrEndpoint.Trim();
        entity.WatermarkField = string.IsNullOrWhiteSpace(req.WatermarkField) ? null : req.WatermarkField.Trim();
        entity.SourceIdField = string.IsNullOrWhiteSpace(req.SourceIdField) ? null : req.SourceIdField.Trim();
        entity.AuthType = string.IsNullOrWhiteSpace(req.AuthType) ? "none" : req.AuthType.Trim().ToLowerInvariant();
        entity.AuthHeaderName = string.IsNullOrWhiteSpace(req.AuthHeaderName) ? null : req.AuthHeaderName.Trim();
        if (!string.IsNullOrWhiteSpace(req.AuthSecret))
            entity.AuthSecretProtected = _protector.Protect(req.AuthSecret);
        else if (entity.AuthType == "none")
            entity.AuthSecretProtected = null;

        entity.IsEnabled = req.IsEnabled;
        entity.SyncIntervalMinutes = Math.Max(0, req.SyncIntervalMinutes);
        entity.NextScheduledSyncAt = entity.IsEnabled && entity.SyncIntervalMinutes > 0
            ? DateTime.UtcNow.AddMinutes(entity.SyncIntervalMinutes)
            : null;

        await _db.SaveChangesAsync(ct);
        return ToDto(entity);
    }

    public async Task<ExternalDataSourceDto?> ToggleEnabledAsync(int id, bool enabled, CancellationToken ct = default)
    {
        var entity = await _db.ExternalDataSources.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (entity is null) return null;

        entity.IsEnabled = enabled;
        entity.NextScheduledSyncAt = enabled && entity.SyncIntervalMinutes > 0
            ? DateTime.UtcNow.AddMinutes(entity.SyncIntervalMinutes)
            : null;
        await _db.SaveChangesAsync(ct);
        return ToDto(entity);
    }

    public async Task<bool> DeleteSourceAsync(int id, CancellationToken ct = default) =>
        await _db.ExternalDataSources.Where(s => s.Id == id).ExecuteDeleteAsync(ct) > 0;

    public async Task<(ExternalDataSourceDto Source, ConnectorTestResult Result)?> TestConnectionAsync(int id, CancellationToken ct = default)
    {
        var entity = await _db.ExternalDataSources.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (entity is null) return null;

        if (!_connectors.TryGetValue(entity.SourceType, out var connector))
        {
            var err = new ConnectorTestResult(false, "error", $"Unsupported source type '{entity.SourceType}'.");
            entity.ConnectionStatus = err.Status;
            entity.StatusMessage = err.Message;
            entity.LastTestedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
            return (ToDto(entity), err);
        }

        var resolved = Resolve(entity);
        var result = await connector.TestConnectionAsync(resolved, ct);

        entity.ConnectionStatus = result.Status;
        entity.StatusMessage = RedactSecret(result.Message, resolved.DecryptedSecret);
        entity.LastTestedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        return (ToDto(entity), result with { Message = entity.StatusMessage });
    }

    public async Task<SyncJobLogDto?> RunSyncAsync(int sourceId, string triggerType = "manual", CancellationToken ct = default)
    {
        var source = await _db.ExternalDataSources.FirstOrDefaultAsync(s => s.Id == sourceId, ct);
        if (source is null) return null;

        var now = DateTime.UtcNow;
        var job = new SyncJobLog
        {
            DataSourceId = source.Id,
            SourceName = source.Name,
            TriggerType = triggerType,
            Status = "failed",
            StartedAt = now,
            WatermarkBefore = source.LastWatermark
        };

        if (!source.IsEnabled && triggerType == "scheduled")
        {
            job.ErrorMessage = "Skipped scheduled sync: source is disabled.";
            job.CompletedAt = DateTime.UtcNow;
            _db.SyncJobLogs.Add(job);
            await _db.SaveChangesAsync(ct);
            return ToJobDto(job);
        }

        if (!_connectors.TryGetValue(source.SourceType, out var connector))
        {
            job.ErrorMessage = $"No connector registered for source type '{source.SourceType}'.";
            job.CompletedAt = DateTime.UtcNow;
            _db.SyncJobLogs.Add(job);
            await _db.SaveChangesAsync(ct);
            return ToJobDto(job);
        }

        var resolved = Resolve(source);
        ConnectorFetchResult fetch;
        try
        {
            fetch = await connector.FetchIncrementalAsync(resolved, source.LastWatermark, ct);
        }
        catch (Exception ex)
        {
            fetch = new ConnectorFetchResult(false, [], source.LastWatermark, ex.Message);
        }

        if (!fetch.Success)
        {
            var safeErr = RedactSecret(fetch.ErrorMessage ?? "Synchronization failed.", resolved.DecryptedSecret);
            job.Status = "failed";
            job.ErrorMessage = safeErr;
            job.CompletedAt = DateTime.UtcNow;
            source.ConnectionStatus = connector.Describe().IsAvailableInEnvironment ? "error" : "unconfigured_dependency";
            source.StatusMessage = safeErr;
            if (source.IsEnabled && source.SyncIntervalMinutes > 0)
                source.NextScheduledSyncAt = DateTime.UtcNow.AddMinutes(source.SyncIntervalMinutes);

            _db.SyncJobLogs.Add(job);
            await _db.SaveChangesAsync(ct);
            return ToJobDto(job);
        }

        job.RecordsRetrieved = fetch.Records.Count;
        var syncSourceType = $"sync:{source.SourceType}";
        var prefix = $"{source.Name}::";

        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        try
        {
            var existingSynced = await _db.FormRecords
                .Where(r => r.SourceType == syncSourceType && r.FileName.StartsWith(prefix))
                .ToListAsync(ct);

            var byFileName = existingSynced.ToDictionary(r => r.FileName, StringComparer.OrdinalIgnoreCase);
            var existingHashes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var exRec in existingSynced)
            {
                var exFields = TryParseFields(exRec.FieldsJson);
                existingHashes.Add(IntegrationService.ComputePayloadHash(syncSourceType, exFields));
            }

            foreach (var item in fetch.Records)
            {
                if (item.Fields.Count == 0)
                {
                    job.FailedRecords++;
                    continue;
                }

                var fields = item.Fields
                    .Select(kv => new FormField
                    {
                        Name = kv.Key.Trim(),
                        Value = kv.Value.Trim(),
                        Confidence = null,
                        Page = 1,
                        Labeled = true
                    })
                    .ToList();

                var hash = IntegrationService.ComputePayloadHash(syncSourceType, fields);
                var recordKey = $"{prefix}{item.ExternalRecordId}";

                if (existingHashes.Contains(hash))
                {
                    job.DuplicatesSkipped++;
                    continue;
                }

                var json = JsonSerializer.Serialize(fields);
                if (byFileName.TryGetValue(recordKey, out var existing))
                {
                    // Update previously synced record only (never alters historical OCR records)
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
                    byFileName[recordKey] = created;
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
            job.Status = "failed";
            job.ErrorMessage = RedactSecret(ex.Message, resolved.DecryptedSecret);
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
        job.WatermarkAfter = fetch.NewWatermark ?? source.LastWatermark;

        source.LastWatermark = job.WatermarkAfter;
        source.LastSuccessfulSyncAt = doneAt;
        source.ConnectionStatus = "connected";
        source.StatusMessage = $"Synced {job.RecordsInserted} inserted, {job.RecordsUpdated} updated, {job.DuplicatesSkipped} duplicate(s) skipped.";
        if (source.IsEnabled && source.SyncIntervalMinutes > 0)
            source.NextScheduledSyncAt = doneAt.AddMinutes(source.SyncIntervalMinutes);

        _db.SyncJobLogs.Add(job);
        await _db.SaveChangesAsync(ct);
        return ToJobDto(job);
    }

    public async Task<SyncJobLogDto?> RetryJobAsync(int jobId, CancellationToken ct = default)
    {
        var job = await _db.SyncJobLogs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null) return null;
        return await RunSyncAsync(job.DataSourceId, "retry", ct);
    }

    public async Task<List<SyncJobLogDto>> ListHistoryAsync(CancellationToken ct = default)
    {
        var logs = await _db.SyncJobLogs.AsNoTracking()
            .OrderByDescending(j => j.StartedAt)
            .ThenByDescending(j => j.Id)
            .Take(200)
            .ToListAsync(ct);
        return logs.Select(ToJobDto).ToList();
    }

    public async Task RunDueScheduledSyncsAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var dueIds = await _db.ExternalDataSources.AsNoTracking()
            .Where(s => s.IsEnabled && s.SyncIntervalMinutes > 0 && (s.NextScheduledSyncAt == null || s.NextScheduledSyncAt <= now))
            .Select(s => s.Id)
            .ToListAsync(ct);

        foreach (var id in dueIds)
        {
            if (ct.IsCancellationRequested) break;
            await RunSyncAsync(id, "scheduled", ct);
        }
    }

    private void ValidateSourceRequest(UpsertDataSourceRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Name))
            throw new ArgumentException("Data source name is required.");
        if (string.IsNullOrWhiteSpace(req.SourceType) || !_connectors.ContainsKey(req.SourceType.Trim()))
            throw new ArgumentException("Unknown source type.");
        if (string.IsNullOrWhiteSpace(req.ConnectionTarget))
            throw new ArgumentException("Connection target (URL, path, or host) is required.");
    }

    private ResolvedSourceConnection Resolve(ExternalDataSource s)
    {
        string? secret = null;
        if (!string.IsNullOrWhiteSpace(s.AuthSecretProtected))
        {
            try { secret = _protector.Unprotect(s.AuthSecretProtected); }
            catch { secret = null; }
        }

        return new ResolvedSourceConnection(
            s.Id,
            s.Name,
            s.SourceType,
            s.DataCategory,
            s.ConnectionTarget,
            s.QueryOrEndpoint,
            s.WatermarkField,
            s.SourceIdField,
            s.AuthType,
            s.AuthHeaderName,
            secret);
    }

    private static string RedactSecret(string message, string? secret)
    {
        if (string.IsNullOrEmpty(secret) || string.IsNullOrEmpty(message))
            return message;
        return message.Replace(secret, "***REDACTED***", StringComparison.Ordinal);
    }

    private static ExternalDataSourceDto ToDto(ExternalDataSource s) => new(
        s.Id,
        s.Name,
        s.SourceType,
        s.DataCategory,
        s.ConnectionTarget,
        s.QueryOrEndpoint,
        s.WatermarkField,
        s.SourceIdField,
        s.AuthType,
        s.AuthHeaderName,
        HasSecret: !string.IsNullOrWhiteSpace(s.AuthSecretProtected),
        MaskedSecret: string.IsNullOrWhiteSpace(s.AuthSecretProtected) ? "None" : "••••••••",
        s.IsEnabled,
        s.SyncIntervalMinutes,
        s.ConnectionStatus,
        s.StatusMessage,
        s.LastTestedAt,
        s.LastSuccessfulSyncAt,
        s.LastWatermark,
        s.NextScheduledSyncAt,
        s.CreatedAt);

    private static SyncJobLogDto ToJobDto(SyncJobLog j) => new(
        j.Id,
        j.DataSourceId,
        j.SourceName,
        j.TriggerType,
        j.Status,
        j.StartedAt,
        j.CompletedAt,
        j.RecordsRetrieved,
        j.RecordsInserted,
        j.RecordsUpdated,
        j.DuplicatesSkipped,
        j.FailedRecords,
        j.WatermarkBefore,
        j.WatermarkAfter,
        j.ErrorMessage);

    private static List<FormField> TryParseFields(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<FormField>>(json) ?? []; }
        catch (JsonException) { return []; }
    }
}
