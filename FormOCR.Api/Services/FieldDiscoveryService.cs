using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using FormOCR.Api.Data;
using FormOCR.Core;
using Microsoft.EntityFrameworkCore;

namespace FormOCR.Api.Services;

public record SourceFormRef(int Id, string FileName, string SourceType, DateTime ProcessedAt);

public record DiscoveredVariableDto(
    int Id,
    string OriginalName,
    string? StandardizedName,
    string Description,
    string DataType,
    string Status,
    int OccurrenceCount,
    int FormCount,
    DateTime FirstSeenAt,
    DateTime LastSeenAt,
    List<string> SampleValues,
    List<SourceFormRef> SourceForms);

public record FieldMappingSuggestionDto(
    int Id,
    int SourceVariableId,
    string SourceOriginalName,
    int? TargetVariableId,
    string? TargetOriginalName,
    string SuggestedStandardName,
    string Reason,
    double SimilarityScore,
    string Status,
    DateTime CreatedAt,
    DateTime? ReviewedAt);

public record VariablesDashboardDto(
    int TotalFormsScanned,
    int TotalVariables,
    int NewVariables,
    int RegisteredVariables,
    int PendingSuggestions,
    int ApprovedMappings,
    int NewlyDiscoveredCount,
    int NewlySuggestedCount,
    List<DiscoveredVariableDto> Variables,
    List<FieldMappingSuggestionDto> Suggestions);

public class FieldDiscoveryService(FormOcrDbContext db)
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly Regex GenericTextRegex = new(@"^Text\s+\d+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CsvRowSuffixRegex = new(@"\s*\(row\s+\d+\)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CamelBoundaryRegex = new(@"(?<=[a-z])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])", RegexOptions.Compiled);

    private static readonly Dictionary<string, string> TokenAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["no"] = "id",
        ["num"] = "id",
        ["nbr"] = "id",
        ["number"] = "id",
        ["code"] = "id",
        ["identifier"] = "id",
        ["mach"] = "machine",
        ["mch"] = "machine",
        ["eq"] = "machine",
        ["equip"] = "machine",
        ["equipment"] = "machine",
        ["op"] = "operator",
        ["oper"] = "operator",
        ["qty"] = "quantity",
        ["qnty"] = "quantity",
        ["cnt"] = "quantity",
        ["count"] = "quantity",
        ["units"] = "quantity",
        ["temp"] = "temperature",
        ["tmp"] = "temperature",
        ["dt"] = "date",
        ["rem"] = "notes",
        ["remark"] = "notes",
        ["remarks"] = "notes",
        ["note"] = "notes",
        ["comment"] = "notes",
        ["comments"] = "notes",
        ["desc"] = "description",
        ["dept"] = "zone",
        ["department"] = "zone",
        ["area"] = "zone",
        ["section"] = "zone",
        ["sec"] = "zone",
        ["tech"] = "technician",
        ["insp"] = "inspector",
        ["sup"] = "supervisor"
    };

    public async Task<(int NewlyDiscovered, int NewlySuggested)> SyncAsync(CancellationToken ct = default)
    {
        var forms = await db.FormRecords.AsNoTracking()
            .OrderBy(r => r.ProcessedAt)
            .ThenBy(r => r.Id)
            .ToListAsync(ct);

        var stats = new Dictionary<string, AggregatedVar>(StringComparer.Ordinal);

        foreach (var form in forms)
        {
            if (!TryParseFields(form.FieldsJson, out var fields))
                continue;

            foreach (var field in fields)
            {
                if (field is null || string.IsNullOrWhiteSpace(field.Name))
                    continue;

                var rawName = field.Name.Trim();
                if (!field.Labeled && GenericTextRegex.IsMatch(rawName))
                    continue;

                var cleanName = CleanVariableName(rawName);
                if (string.IsNullOrWhiteSpace(cleanName))
                    continue;

                var key = NormalizeKey(cleanName);
                if (!stats.TryGetValue(key, out var agg))
                {
                    agg = new AggregatedVar(cleanName, form.ProcessedAt);
                    stats[key] = agg;
                }

                agg.OccurrenceCount++;
                agg.FormIds.Add(form.Id);
                if (form.ProcessedAt < agg.FirstSeenAt) agg.FirstSeenAt = form.ProcessedAt;
                if (form.ProcessedAt > agg.LastSeenAt) agg.LastSeenAt = form.ProcessedAt;

                var val = (field.Value ?? "").Trim();
                if (val.Length > 0 && agg.SampleValues.Count < 5 && !agg.SampleValues.Contains(val))
                    agg.SampleValues.Add(val);
            }
        }

        var existingVars = await db.DiscoveredVariables.ToListAsync(ct);
        var byKey = existingVars.ToDictionary(v => v.NormalizedKey, StringComparer.Ordinal);
        int newlyDiscovered = 0;

        foreach (var (key, agg) in stats)
        {
            var formIds = agg.FormIds.OrderBy(x => x).ToList();
            if (byKey.TryGetValue(key, out var existing))
            {
                existing.OccurrenceCount = agg.OccurrenceCount;
                existing.FormCount = formIds.Count;
                existing.FirstSeenAt = agg.FirstSeenAt;
                existing.LastSeenAt = agg.LastSeenAt;
                existing.SampleValuesJson = JsonSerializer.Serialize(agg.SampleValues);
                existing.SourceFormIdsJson = JsonSerializer.Serialize(formIds);
            }
            else
            {
                var created = new DiscoveredVariable
                {
                    OriginalName = agg.DisplayName,
                    NormalizedKey = key,
                    DataType = InferDataType(agg.SampleValues),
                    Status = "new",
                    FirstSeenAt = agg.FirstSeenAt,
                    LastSeenAt = agg.LastSeenAt,
                    OccurrenceCount = agg.OccurrenceCount,
                    FormCount = formIds.Count,
                    SampleValuesJson = JsonSerializer.Serialize(agg.SampleValues),
                    SourceFormIdsJson = JsonSerializer.Serialize(formIds)
                };
                db.DiscoveredVariables.Add(created);
                byKey[key] = created;
                newlyDiscovered++;
            }
        }

        // Remove counts for variables whose forms were all deleted while keeping admin-registered metadata intact.
        foreach (var existing in existingVars)
        {
            if (stats.ContainsKey(existing.NormalizedKey))
                continue;

            existing.OccurrenceCount = 0;
            existing.FormCount = 0;
            existing.SampleValuesJson = "[]";
            existing.SourceFormIdsJson = "[]";
        }

        await db.SaveChangesAsync(ct);

        int newlySuggested = await GenerateSuggestionsAsync(ct);
        return (newlyDiscovered, newlySuggested);
    }

    public async Task<VariablesDashboardDto> GetDashboardAsync(
        int newlyDiscovered = 0,
        int newlySuggested = 0,
        CancellationToken ct = default)
    {
        var forms = await db.FormRecords.AsNoTracking()
            .Select(r => new SourceFormRef(r.Id, r.FileName, r.SourceType, r.ProcessedAt))
            .ToListAsync(ct);
        var formLookup = forms.ToDictionary(f => f.Id);

        var vars = await db.DiscoveredVariables.AsNoTracking()
            .OrderByDescending(v => v.Status == "new")
            .ThenByDescending(v => v.FormCount)
            .ThenBy(v => v.OriginalName)
            .ToListAsync(ct);

        var varDtos = vars.Select(v =>
        {
            var samples = DeserializeList<string>(v.SampleValuesJson);
            var formIds = DeserializeList<int>(v.SourceFormIdsJson);
            var refs = formIds
                .Where(formLookup.ContainsKey)
                .Select(id => formLookup[id])
                .OrderByDescending(f => f.ProcessedAt)
                .ToList();

            return new DiscoveredVariableDto(
                v.Id,
                v.OriginalName,
                v.StandardizedName,
                v.Description,
                v.DataType,
                v.Status,
                v.OccurrenceCount,
                v.FormCount,
                v.FirstSeenAt,
                v.LastSeenAt,
                samples,
                refs);
        }).ToList();

        var varNameById = vars.ToDictionary(v => v.Id, v => v.OriginalName);
        var suggestions = await db.FieldMappingSuggestions.AsNoTracking()
            .OrderByDescending(s => s.Status == "pending")
            .ThenByDescending(s => s.SimilarityScore)
            .ThenByDescending(s => s.CreatedAt)
            .ToListAsync(ct);

        var suggestionDtos = suggestions.Select(s => new FieldMappingSuggestionDto(
            s.Id,
            s.SourceVariableId,
            varNameById.GetValueOrDefault(s.SourceVariableId, $"Var #{s.SourceVariableId}"),
            s.TargetVariableId,
            s.TargetVariableId.HasValue ? varNameById.GetValueOrDefault(s.TargetVariableId.Value) : null,
            s.SuggestedStandardName,
            s.Reason,
            s.SimilarityScore,
            s.Status,
            s.CreatedAt,
            s.ReviewedAt)).ToList();

        return new VariablesDashboardDto(
            forms.Count,
            varDtos.Count,
            varDtos.Count(v => v.Status == "new"),
            varDtos.Count(v => v.Status == "registered"),
            suggestionDtos.Count(s => s.Status == "pending"),
            suggestionDtos.Count(s => s.Status is "approved" or "modified"),
            newlyDiscovered,
            newlySuggested,
            varDtos,
            suggestionDtos);
    }

    public async Task<DiscoveredVariable?> UpdateVariableAsync(
        int id,
        string? standardizedName,
        string? description,
        string? dataType,
        CancellationToken ct = default)
    {
        var variable = await db.DiscoveredVariables.FirstOrDefaultAsync(v => v.Id == id, ct);
        if (variable is null) return null;

        variable.StandardizedName = string.IsNullOrWhiteSpace(standardizedName) ? null : standardizedName.Trim();
        variable.Description = (description ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(dataType))
            variable.DataType = dataType.Trim().ToLowerInvariant();
        variable.Status = "registered";

        await db.SaveChangesAsync(ct);
        return variable;
    }

    public async Task<FieldMappingSuggestion?> ReviewMappingAsync(
        int mappingId,
        string action,
        string? standardizedName,
        CancellationToken ct = default)
    {
        var suggestion = await db.FieldMappingSuggestions.FirstOrDefaultAsync(m => m.Id == mappingId, ct);
        if (suggestion is null) return null;

        var normalizedAction = (action ?? "").Trim().ToLowerInvariant();
        var now = DateTime.UtcNow;

        if (normalizedAction is "approve" or "modify")
        {
            var finalName = string.IsNullOrWhiteSpace(standardizedName)
                ? suggestion.SuggestedStandardName
                : standardizedName.Trim();

            suggestion.SuggestedStandardName = finalName;
            suggestion.Status = normalizedAction == "modify" ? "modified" : "approved";
            suggestion.ReviewedAt = now;

            var sourceVar = await db.DiscoveredVariables.FirstOrDefaultAsync(v => v.Id == suggestion.SourceVariableId, ct);
            if (sourceVar is not null)
            {
                sourceVar.StandardizedName = finalName;
                sourceVar.Status = "registered";
            }

            if (suggestion.TargetVariableId.HasValue)
            {
                var targetVar = await db.DiscoveredVariables.FirstOrDefaultAsync(v => v.Id == suggestion.TargetVariableId.Value, ct);
                if (targetVar is not null && string.IsNullOrWhiteSpace(targetVar.StandardizedName))
                {
                    targetVar.StandardizedName = finalName;
                    targetVar.Status = "registered";
                }
            }
        }
        else if (normalizedAction == "reject")
        {
            suggestion.Status = "rejected";
            suggestion.ReviewedAt = now;
        }
        else
        {
            throw new ArgumentException("Action must be 'approve', 'modify', or 'reject'.", nameof(action));
        }

        await db.SaveChangesAsync(ct);
        return suggestion;
    }

    private async Task<int> GenerateSuggestionsAsync(CancellationToken ct)
    {
        var vars = await db.DiscoveredVariables
            .Where(v => v.OccurrenceCount > 0)
            .OrderBy(v => v.Id)
            .ToListAsync(ct);

        var existing = await db.FieldMappingSuggestions.AsNoTracking().ToListAsync(ct);
        var seenPairs = new HashSet<(int, int)>();
        foreach (var m in existing)
        {
            if (m.TargetVariableId.HasValue)
            {
                seenPairs.Add((m.SourceVariableId, m.TargetVariableId.Value));
                seenPairs.Add((m.TargetVariableId.Value, m.SourceVariableId));
            }
        }

        int added = 0;
        var now = DateTime.UtcNow;

        for (int i = 0; i < vars.Count; i++)
        {
            for (int j = i + 1; j < vars.Count; j++)
            {
                var a = vars[i];
                var b = vars[j];
                if (seenPairs.Contains((a.Id, b.Id)))
                    continue;

                if (!string.IsNullOrWhiteSpace(a.StandardizedName)
                    && string.Equals(a.StandardizedName, b.StandardizedName, StringComparison.OrdinalIgnoreCase))
                    continue;

                var (score, reason) = ComputeSimilarity(a.OriginalName, b.OriginalName);
                if (score < 0.65)
                    continue;

                // Prefer mapping a new/unregistered variable onto an already-registered or higher-frequency one.
                var (source, target) = PickDirection(a, b);
                if (!string.IsNullOrWhiteSpace(source.StandardizedName))
                    continue;

                var suggestedName = !string.IsNullOrWhiteSpace(target.StandardizedName)
                    ? target.StandardizedName!
                    : target.OriginalName;

                db.FieldMappingSuggestions.Add(new FieldMappingSuggestion
                {
                    SourceVariableId = source.Id,
                    TargetVariableId = target.Id,
                    SuggestedStandardName = suggestedName,
                    Reason = reason,
                    SimilarityScore = Math.Round(score, 3),
                    Status = "pending",
                    CreatedAt = now
                });

                seenPairs.Add((a.Id, b.Id));
                seenPairs.Add((b.Id, a.Id));
                added++;
            }
        }

        if (added > 0)
            await db.SaveChangesAsync(ct);

        return added;
    }

    private static (DiscoveredVariable Source, DiscoveredVariable Target) PickDirection(
        DiscoveredVariable a,
        DiscoveredVariable b)
    {
        bool aReg = a.Status == "registered" || !string.IsNullOrWhiteSpace(a.StandardizedName);
        bool bReg = b.Status == "registered" || !string.IsNullOrWhiteSpace(b.StandardizedName);

        if (aReg && !bReg) return (b, a);
        if (bReg && !aReg) return (a, b);
        if (a.FormCount != b.FormCount) return a.FormCount > b.FormCount ? (b, a) : (a, b);
        return a.FirstSeenAt <= b.FirstSeenAt ? (b, a) : (a, b);
    }

    public static (double Score, string Reason) ComputeSimilarity(string nameA, string nameB)
    {
        var tokensA = Tokenize(nameA);
        var tokensB = Tokenize(nameB);
        if (tokensA.Count == 0 || tokensB.Count == 0)
            return (0, "");

        var canonA = tokensA.Select(t => TokenAliases.GetValueOrDefault(t, t)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var canonB = tokensB.Select(t => TokenAliases.GetValueOrDefault(t, t)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        int overlap = canonA.Count(canonB.Contains);
        double dice = (2.0 * overlap) / (canonA.Count + canonB.Count);

        var compactA = string.Concat(tokensA).ToLowerInvariant();
        var compactB = string.Concat(tokensB).ToLowerInvariant();
        int dist = Levenshtein(compactA, compactB);
        double lev = 1.0 - (double)dist / Math.Max(compactA.Length, compactB.Length);

        if (dice >= lev)
        {
            bool usedAlias = !tokensA.ToHashSet(StringComparer.OrdinalIgnoreCase)
                .SetEquals(canonA) || !tokensB.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(canonB);
            var kind = usedAlias ? "Alias/token similarity" : "Token overlap";
            return (dice, $"{kind} ({Math.Round(dice * 100)}%) with '{nameB}'");
        }

        return (lev, $"Name similarity ({Math.Round(lev * 100)}%) with '{nameB}'");
    }

    private static List<string> Tokenize(string name)
    {
        var splitCamel = CamelBoundaryRegex.Replace(name, " ");
        return Regex.Matches(splitCamel.ToLowerInvariant(), @"[a-z0-9]+")
            .Select(m => m.Value)
            .ToList();
    }

    private static int Levenshtein(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (int j = 0; j <= b.Length; j++) d[0, j] = j;

        for (int i = 1; i <= a.Length; i++)
        {
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                d[i, j] = Math.Min(
                    Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1),
                    d[i - 1, j - 1] + cost);
            }
        }
        return d[a.Length, b.Length];
    }

    public static string CleanVariableName(string raw)
    {
        var s = raw.Trim().TrimEnd(':').Trim();
        s = CsvRowSuffixRegex.Replace(s, "").Trim();
        return Regex.Replace(s, @"\s+", " ");
    }

    public static string NormalizeKey(string cleanName) =>
        Regex.Replace(cleanName.Trim().ToLowerInvariant(), @"\s+", " ");

    public static string InferDataType(IEnumerable<string> values)
    {
        var list = values.Where(v => !string.IsNullOrWhiteSpace(v)).ToList();
        if (list.Count == 0) return "string";

        if (list.All(v => decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out _)))
            return "number";

        if (list.All(v => v.Equals("true", StringComparison.OrdinalIgnoreCase)
            || v.Equals("false", StringComparison.OrdinalIgnoreCase)
            || v.Equals("yes", StringComparison.OrdinalIgnoreCase)
            || v.Equals("no", StringComparison.OrdinalIgnoreCase)
            || v.Equals("pass", StringComparison.OrdinalIgnoreCase)
            || v.Equals("fail", StringComparison.OrdinalIgnoreCase)))
            return "boolean";

        if (list.All(v => DateTime.TryParseExact(
                v,
                ["dd/MM/yyyy", "dd-MM-yyyy", "d/M/yyyy", "yyyy-MM-dd", "MM/dd/yyyy"],
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out _)))
            return "date";

        if (list.All(v => Regex.IsMatch(v, @"^[A-Za-z0-9]+[-_][A-Za-z0-9-]+$")))
            return "identifier";

        return "string";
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

    private static List<T> DeserializeList<T>(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<T>>(json, JsonOpts) ?? []; }
        catch (JsonException) { return []; }
    }

    private sealed class AggregatedVar(string displayName, DateTime seenAt)
    {
        public string DisplayName { get; } = displayName;
        public DateTime FirstSeenAt { get; set; } = seenAt;
        public DateTime LastSeenAt { get; set; } = seenAt;
        public int OccurrenceCount { get; set; }
        public HashSet<int> FormIds { get; } = [];
        public List<string> SampleValues { get; } = [];
    }
}
