using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FormOCR.Api.Data;
using FormOCR.Core;
using Microsoft.EntityFrameworkCore;

namespace FormOCR.Api.Services;

public record IntegrationRuleDto(
    int VariableId,
    string OriginalName,
    string? StandardizedName,
    string? TargetFieldName,
    string DataType,
    string RegistryStatus,
    bool IsRequired,
    bool ApprovedForIntegration,
    int OccurrenceCount,
    int FormCount);

public record IntegrationPreviewRecordDto(
    int FormId,
    string FileName,
    string SourceType,
    DateTime ProcessedAt,
    string Status, // ready, invalid, duplicate, integrated
    string PayloadHash,
    int? DuplicateOfFormId,
    List<string> Errors,
    List<string> Warnings,
    List<IntegrationMappedFieldPayload> MappedFields,
    List<IntegrationUnmappedFieldPayload> UnmappedFields);

public record IntegrationPreviewSummaryDto(
    int TotalLegacyForms,
    int ReadyForIntegration,
    int ValidationErrorRecords,
    int DuplicateRecords,
    int AlreadyIntegratedRecords,
    int UnmappedVariablesCount);

public record IntegrationPreviewResponseDto(
    TargetStatusDto Target,
    IntegrationPreviewSummaryDto Summary,
    List<IntegrationRuleDto> FieldRules,
    List<IntegrationPreviewRecordDto> Records);

public record IntegrationAttemptItemDto(
    int LogId,
    int FormId,
    string FileName,
    string Status,
    string? ErrorMessage);

public record IntegrationExecutionSummaryDto(
    int Requested,
    int Integrated,
    int Failed,
    int SkippedInvalid,
    int SkippedDuplicate,
    int SkippedAlreadyIntegrated,
    List<IntegrationAttemptItemDto> Results);

public record IntegrationLogDto(
    int Id,
    int FormId,
    string FileName,
    string SourceType,
    string Status,
    string TargetSystem,
    int MappedFieldCount,
    int UnmappedFieldCount,
    string PayloadSnapshotJson,
    string? ErrorMessage,
    DateTime AttemptedAt,
    DateTime? IntegratedAt);

public record IntegrationHistoryResponseDto(
    TargetStatusDto Target,
    int IntegratedCount,
    int FailedCount,
    int PendingCount,
    List<IntegrationLogDto> Logs,
    List<IntegrationPreviewRecordDto> PendingForms);

public class IntegrationService(
    FormOcrDbContext db,
    FieldDiscoveryService discovery,
    IIntegrationTargetAdapter targetAdapter)
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly Regex GenericTextRegex = new(@"^Text\s+\d+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public async Task<IntegrationPreviewResponseDto> BuildPreviewAsync(CancellationToken ct = default)
    {
        await discovery.SyncAsync(ct);

        var forms = await db.FormRecords.AsNoTracking()
            .OrderByDescending(r => r.ProcessedAt)
            .ThenByDescending(r => r.Id)
            .ToListAsync(ct);

        var variables = await db.DiscoveredVariables.AsNoTracking()
            .OrderBy(v => v.OriginalName)
            .ToListAsync(ct);

        var rules = await db.IntegrationFieldRules.AsNoTracking().ToListAsync(ct);
        var rulesByVarId = rules.ToDictionary(r => r.VariableId);

        var logs = await db.IntegrationLogs.AsNoTracking()
            .OrderByDescending(l => l.AttemptedAt)
            .ToListAsync(ct);

        var integratedFormIds = logs
            .Where(l => l.Status == "integrated")
            .Select(l => l.FormId)
            .ToHashSet();

        var integratedHashToFormId = logs
            .Where(l => l.Status == "integrated" && !string.IsNullOrWhiteSpace(l.PayloadHash))
            .GroupBy(l => l.PayloadHash)
            .ToDictionary(g => g.Key, g => g.First().FormId);

        var varByKey = variables.ToDictionary(v => v.NormalizedKey, StringComparer.Ordinal);
        var requiredVars = variables
            .Where(v => rulesByVarId.TryGetValue(v.Id, out var r) && r.IsRequired)
            .ToList();

        var previewRecords = new List<IntegrationPreviewRecordDto>(forms.Count);
        var seenBatchHashes = new Dictionary<string, int>(StringComparer.Ordinal);

        // Evaluate oldest-to-newest for deterministic duplicate detection, then restore newest-first order.
        foreach (var form in forms.OrderBy(f => f.ProcessedAt).ThenBy(f => f.Id))
        {
            var eval = EvaluateForm(form, varByKey, rulesByVarId, requiredVars, integratedFormIds, integratedHashToFormId, seenBatchHashes);
            if (!string.IsNullOrWhiteSpace(eval.PayloadHash) && eval.Status != "invalid")
                seenBatchHashes.TryAdd(eval.PayloadHash, form.Id);

            previewRecords.Add(eval);
        }

        previewRecords.Reverse();

        var ruleDtos = variables.Select(v =>
        {
            rulesByVarId.TryGetValue(v.Id, out var r);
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

        var unmappedVarCount = ruleDtos.Count(r =>
            r.OccurrenceCount > 0
            && (string.IsNullOrWhiteSpace(r.StandardizedName) && string.IsNullOrWhiteSpace(r.TargetFieldName) || !r.ApprovedForIntegration));

        var summary = new IntegrationPreviewSummaryDto(
            TotalLegacyForms: previewRecords.Count,
            ReadyForIntegration: previewRecords.Count(r => r.Status == "ready"),
            ValidationErrorRecords: previewRecords.Count(r => r.Status == "invalid"),
            DuplicateRecords: previewRecords.Count(r => r.Status == "duplicate"),
            AlreadyIntegratedRecords: previewRecords.Count(r => r.Status == "integrated"),
            UnmappedVariablesCount: unmappedVarCount);

        return new IntegrationPreviewResponseDto(
            targetAdapter.Describe(),
            summary,
            ruleDtos,
            previewRecords);
    }

    public async Task<IntegrationFieldRule?> UpsertFieldRuleAsync(
        int variableId,
        string? targetFieldName,
        bool isRequired,
        bool approvedForIntegration,
        string? dataType,
        string? standardizedName,
        CancellationToken ct = default)
    {
        var variable = await db.DiscoveredVariables.FirstOrDefaultAsync(v => v.Id == variableId, ct);
        if (variable is null) return null;

        if (!string.IsNullOrWhiteSpace(dataType))
            variable.DataType = dataType.Trim().ToLowerInvariant();

        if (standardizedName is not null)
        {
            variable.StandardizedName = string.IsNullOrWhiteSpace(standardizedName) ? null : standardizedName.Trim();
            if (!string.IsNullOrWhiteSpace(variable.StandardizedName))
                variable.Status = "registered";
        }

        var rule = await db.IntegrationFieldRules.FirstOrDefaultAsync(r => r.VariableId == variableId, ct);
        if (rule is null)
        {
            rule = new IntegrationFieldRule
            {
                VariableId = variableId,
                TargetFieldName = string.IsNullOrWhiteSpace(targetFieldName) ? null : targetFieldName.Trim(),
                IsRequired = isRequired,
                ApprovedForIntegration = approvedForIntegration,
                UpdatedAt = DateTime.UtcNow
            };
            db.IntegrationFieldRules.Add(rule);
        }
        else
        {
            rule.TargetFieldName = string.IsNullOrWhiteSpace(targetFieldName) ? null : targetFieldName.Trim();
            rule.IsRequired = isRequired;
            rule.ApprovedForIntegration = approvedForIntegration;
            rule.UpdatedAt = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);
        return rule;
    }

    public async Task<IntegrationExecutionSummaryDto> ExecuteAsync(IReadOnlyCollection<int> formIds, CancellationToken ct = default)
    {
        var distinctIds = formIds.Distinct().ToList();
        if (distinctIds.Count == 0)
            return new IntegrationExecutionSummaryDto(0, 0, 0, 0, 0, 0, []);

        var targetInfo = targetAdapter.Describe();
        var preview = await BuildPreviewAsync(ct);
        var byFormId = preview.Records.ToDictionary(r => r.FormId);

        int integrated = 0, failed = 0, skippedInvalid = 0, skippedDuplicate = 0, skippedIntegrated = 0;
        var results = new List<IntegrationAttemptItemDto>();

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        foreach (var formId in distinctIds)
        {
            if (!byFormId.TryGetValue(formId, out var rec))
            {
                skippedInvalid++;
                results.Add(new IntegrationAttemptItemDto(0, formId, $"Form #{formId}", "not_found", "Form record does not exist."));
                continue;
            }

            if (rec.Status == "integrated")
            {
                skippedIntegrated++;
                results.Add(new IntegrationAttemptItemDto(0, formId, rec.FileName, "skipped_integrated", "Already integrated previously."));
                continue;
            }

            if (rec.Status == "duplicate")
            {
                skippedDuplicate++;
                results.Add(new IntegrationAttemptItemDto(0, formId, rec.FileName, "skipped_duplicate",
                    rec.DuplicateOfFormId.HasValue ? $"Potential duplicate of Form #{rec.DuplicateOfFormId}." : "Potential duplicate record."));
                continue;
            }

            if (rec.Status == "invalid")
            {
                skippedInvalid++;
                results.Add(new IntegrationAttemptItemDto(0, formId, rec.FileName, "skipped_invalid", string.Join("; ", rec.Errors)));
                continue;
            }

            var payload = new IntegrationRecordPayload(
                rec.FormId,
                rec.FileName,
                rec.SourceType,
                rec.ProcessedAt,
                rec.PayloadHash,
                rec.MappedFields,
                rec.UnmappedFields);

            var snapshotJson = JsonSerializer.Serialize(payload);
            var now = DateTime.UtcNow;

            TargetPushResult push;
            try
            {
                push = await targetAdapter.PushAsync(payload, ct);
            }
            catch (Exception ex)
            {
                push = new TargetPushResult(false, ex.Message);
            }

            var log = new IntegrationLog
            {
                FormId = rec.FormId,
                FileName = rec.FileName,
                SourceType = rec.SourceType,
                PayloadHash = rec.PayloadHash,
                Status = push.Success ? "integrated" : "failed",
                TargetSystem = targetInfo.TargetName,
                MappedFieldCount = rec.MappedFields.Count,
                UnmappedFieldCount = rec.UnmappedFields.Count,
                PayloadSnapshotJson = snapshotJson,
                ErrorMessage = push.Success ? null : (push.ErrorMessage ?? "Unknown integration error."),
                AttemptedAt = now,
                IntegratedAt = push.Success ? now : null
            };

            db.IntegrationLogs.Add(log);
            await db.SaveChangesAsync(ct);

            if (push.Success) integrated++;
            else failed++;

            results.Add(new IntegrationAttemptItemDto(log.Id, log.FormId, log.FileName, log.Status, log.ErrorMessage));
        }

        await tx.CommitAsync(ct);

        return new IntegrationExecutionSummaryDto(
            distinctIds.Count,
            integrated,
            failed,
            skippedInvalid,
            skippedDuplicate,
            skippedIntegrated,
            results);
    }

    public async Task<IntegrationHistoryResponseDto> GetHistoryAsync(CancellationToken ct = default)
    {
        var preview = await BuildPreviewAsync(ct);
        var logs = await db.IntegrationLogs.AsNoTracking()
            .OrderByDescending(l => l.AttemptedAt)
            .ThenByDescending(l => l.Id)
            .Select(l => new IntegrationLogDto(
                l.Id,
                l.FormId,
                l.FileName,
                l.SourceType,
                l.Status,
                l.TargetSystem,
                l.MappedFieldCount,
                l.UnmappedFieldCount,
                l.PayloadSnapshotJson,
                l.ErrorMessage,
                l.AttemptedAt,
                l.IntegratedAt))
            .ToListAsync(ct);

        var pendingForms = preview.Records
            .Where(r => r.Status is "ready" or "invalid" or "duplicate")
            .ToList();

        return new IntegrationHistoryResponseDto(
            preview.Target,
            logs.Count(l => l.Status == "integrated"),
            logs.Count(l => l.Status == "failed"),
            pendingForms.Count,
            logs,
            pendingForms);
    }

    public async Task<IntegrationExecutionSummaryDto?> RetryLogAsync(int logId, CancellationToken ct = default)
    {
        var log = await db.IntegrationLogs.AsNoTracking().FirstOrDefaultAsync(l => l.Id == logId, ct);
        if (log is null) return null;
        return await ExecuteAsync([log.FormId], ct);
    }

    private static IntegrationPreviewRecordDto EvaluateForm(
        FormRecord form,
        Dictionary<string, DiscoveredVariable> varByKey,
        Dictionary<int, IntegrationFieldRule> rulesByVarId,
        List<DiscoveredVariable> requiredVars,
        HashSet<int> integratedFormIds,
        Dictionary<string, int> integratedHashToFormId,
        Dictionary<string, int> seenBatchHashes)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var mapped = new List<IntegrationMappedFieldPayload>();
        var unmapped = new List<IntegrationUnmappedFieldPayload>();

        if (string.IsNullOrWhiteSpace(form.FileName))
            errors.Add("Missing source filename.");

        if (!TryParseFields(form.FieldsJson, out var fields))
        {
            errors.Add("Malformed FieldsJson; unable to parse extracted fields.");
            return new IntegrationPreviewRecordDto(
                form.Id, form.FileName, form.SourceType, form.ProcessedAt,
                "invalid", "", null, errors, warnings, mapped, unmapped);
        }

        var validFields = fields.Where(f => f is not null).ToList();
        if (validFields.Count == 0)
            errors.Add("Form contains no extracted fields.");

        var presentKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var field in validFields)
        {
            var rawName = (field.Name ?? "").Trim();
            var value = (field.Value ?? "").Trim();

            if (!field.Labeled && GenericTextRegex.IsMatch(rawName))
            {
                unmapped.Add(new IntegrationUnmappedFieldPayload(
                    rawName, value, field.Confidence, field.Page > 0 ? field.Page : 1, false,
                    "Unlabeled text segment preserved without mapping"));
                continue;
            }

            var cleanName = FieldDiscoveryService.CleanVariableName(rawName);
            var key = FieldDiscoveryService.NormalizeKey(cleanName);
            if (!string.IsNullOrEmpty(value))
                presentKeys.Add(key);

            if (field.Labeled && string.IsNullOrWhiteSpace(value))
                warnings.Add($"Missing value for '{rawName}'.");

            if (field.Confidence is < 0.75)
                warnings.Add($"Low OCR confidence ({Math.Round(field.Confidence.Value * 100)}%) on '{rawName}'.");

            if (varByKey.TryGetValue(key, out var variable))
            {
                rulesByVarId.TryGetValue(variable.Id, out var rule);
                bool approved = rule?.ApprovedForIntegration ?? true;
                var targetName = !string.IsNullOrWhiteSpace(rule?.TargetFieldName)
                    ? rule!.TargetFieldName!
                    : variable.StandardizedName;

                if (!string.IsNullOrWhiteSpace(value) && !IsValidValueForType(value, variable.DataType, out var typeErr))
                    errors.Add($"Field '{rawName}' expects {variable.DataType}: {typeErr}");

                if (rule?.IsRequired == true && string.IsNullOrWhiteSpace(value))
                    errors.Add($"Required field '{rawName}' has an empty value.");

                if (approved && !string.IsNullOrWhiteSpace(targetName))
                {
                    mapped.Add(new IntegrationMappedFieldPayload(
                        rawName,
                        targetName,
                        value,
                        variable.DataType,
                        field.Confidence,
                        field.Page > 0 ? field.Page : 1));
                }
                else
                {
                    unmapped.Add(new IntegrationUnmappedFieldPayload(
                        rawName,
                        value,
                        field.Confidence,
                        field.Page > 0 ? field.Page : 1,
                        field.Labeled,
                        !approved ? "Excluded from target mapping by administrator" : "Variable has no approved standardized mapping yet"));
                }
            }
            else
            {
                unmapped.Add(new IntegrationUnmappedFieldPayload(
                    rawName, value, field.Confidence, field.Page > 0 ? field.Page : 1, field.Labeled,
                    "Unregistered variable preserved in unmapped payload"));
            }
        }

        foreach (var req in requiredVars)
        {
            if (!presentKeys.Contains(req.NormalizedKey))
                errors.Add($"Missing required variable '{req.StandardizedName ?? req.OriginalName}'.");
        }

        var hash = ComputePayloadHash(form.SourceType, validFields);
        int? dupOf = null;
        string status;

        if (integratedFormIds.Contains(form.Id))
        {
            status = "integrated";
        }
        else if (errors.Count > 0)
        {
            status = "invalid";
        }
        else if (integratedHashToFormId.TryGetValue(hash, out var prevIntId) && prevIntId != form.Id)
        {
            dupOf = prevIntId;
            warnings.Add($"Content matches already-integrated Form #{prevIntId}.");
            status = "duplicate";
        }
        else if (seenBatchHashes.TryGetValue(hash, out var prevBatchId) && prevBatchId != form.Id)
        {
            dupOf = prevBatchId;
            warnings.Add($"Potential duplicate of Form #{prevBatchId}.");
            status = "duplicate";
        }
        else
        {
            status = "ready";
        }

        if (unmapped.Count > 0 && mapped.Count == 0 && errors.Count == 0)
            warnings.Add("All fields are currently unmapped; original names/values will be preserved in unmapped payload.");

        return new IntegrationPreviewRecordDto(
            form.Id,
            form.FileName,
            form.SourceType,
            form.ProcessedAt,
            status,
            hash,
            dupOf,
            errors,
            warnings,
            mapped,
            unmapped);
    }

    public static bool IsValidValueForType(string value, string dataType, out string error)
    {
        error = "";
        switch ((dataType ?? "string").Trim().ToLowerInvariant())
        {
            case "number":
                if (decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out _))
                    return true;
                error = $"'{value}' is not a valid number.";
                return false;

            case "date":
                string[] formats = ["dd/MM/yyyy", "d/M/yyyy", "dd-MM-yyyy", "d-M-yyyy", "yyyy-MM-dd", "MM/dd/yyyy", "M/d/yyyy"];
                if (DateTime.TryParseExact(value, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    return true;
                if (!value.All(char.IsDigit) && DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    return true;
                error = $"'{value}' is not a recognized date.";
                return false;

            case "boolean":
                if (value.Equals("true", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("false", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("yes", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("no", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("pass", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("fail", StringComparison.OrdinalIgnoreCase)
                    || value == "0" || value == "1")
                    return true;
                error = $"'{value}' is not a valid boolean.";
                return false;

            default:
                return true;
        }
    }

    public static string ComputePayloadHash(string sourceType, IEnumerable<FormField> fields)
    {
        var canonical = fields
            .Where(f => f is not null && !string.IsNullOrWhiteSpace(f.Name))
            .Select(f =>
            {
                var k = FieldDiscoveryService.NormalizeKey(FieldDiscoveryService.CleanVariableName(f.Name));
                var v = (f.Value ?? "").Trim().ToLowerInvariant();
                return $"{k}={v}";
            })
            .OrderBy(s => s, StringComparer.Ordinal);

        var joined = $"{sourceType.Trim().ToLowerInvariant()}|{string.Join("|", canonical)}";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(joined));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static bool TryParseFields(string? json, out List<FormField> fields)
    {
        fields = [];
        if (string.IsNullOrWhiteSpace(json)) return true;
        try
        {
            var parsed = JsonSerializer.Deserialize<List<FormField>>(json, JsonOpts);
            if (parsed is null) return false;
            fields = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
