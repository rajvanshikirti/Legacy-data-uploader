using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using FormOCR.Core;
using Microsoft.Data.Sqlite;

namespace FormOCR.Api.Services;

public record ConnectorCapabilityDto(
    string SourceType,
    string DisplayName,
    bool IsAvailableInEnvironment,
    string Description,
    string? MissingDependencyNote);

public record ResolvedSourceConnection(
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
    string? DecryptedSecret);

public record ExternalRecordItem(
    string ExternalRecordId,
    string? WatermarkValue,
    Dictionary<string, string> Fields);

public record ConnectorTestResult(bool Success, string Status, string Message);

public record ConnectorFetchResult(
    bool Success,
    List<ExternalRecordItem> Records,
    string? NewWatermark,
    string? ErrorMessage = null);

public interface IDataSourceConnector
{
    string SourceType { get; }
    ConnectorCapabilityDto Describe();
    Task<ConnectorTestResult> TestConnectionAsync(ResolvedSourceConnection source, CancellationToken ct = default);
    Task<ConnectorFetchResult> FetchIncrementalAsync(ResolvedSourceConnection source, string? lastWatermark, CancellationToken ct = default);
}

public class CsvExcelConnector : IDataSourceConnector
{
    public string SourceType => "csv_excel";

    public ConnectorCapabilityDto Describe() => new(
        SourceType,
        "CSV / Excel File or Folder",
        IsAvailableInEnvironment: true,
        "Reads structured manufacturing tables from local .csv or .xlsx files or drop folders incrementally.",
        MissingDependencyNote: null);

    public Task<ConnectorTestResult> TestConnectionAsync(ResolvedSourceConnection source, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(source.ConnectionTarget))
            return Task.FromResult(new ConnectorTestResult(false, "error", "File or directory path is required."));

        var target = source.ConnectionTarget.Trim();
        if (File.Exists(target))
        {
            var ext = Path.GetExtension(target).ToLowerInvariant();
            if (ext is not ".csv" and not ".xlsx")
                return Task.FromResult(new ConnectorTestResult(false, "error", $"Unsupported file extension '{ext}'. Use .csv or .xlsx."));
            return Task.FromResult(new ConnectorTestResult(true, "connected", $"Accessible file '{Path.GetFileName(target)}'."));
        }

        if (Directory.Exists(target))
        {
            var files = Directory.EnumerateFiles(target)
                .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".csv" or ".xlsx")
                .ToList();
            return Task.FromResult(new ConnectorTestResult(true, "connected", $"Accessible folder with {files.Count} CSV/Excel file(s)."));
        }

        return Task.FromResult(new ConnectorTestResult(false, "error", $"Path not found: '{target}'."));
    }

    public async Task<ConnectorFetchResult> FetchIncrementalAsync(ResolvedSourceConnection source, string? lastWatermark, CancellationToken ct = default)
    {
        var target = source.ConnectionTarget.Trim();
        var files = new List<string>();
        if (File.Exists(target))
            files.Add(target);
        else if (Directory.Exists(target))
            files.AddRange(Directory.EnumerateFiles(target)
                .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".csv" or ".xlsx")
                .OrderBy(f => f));
        else
            return new ConnectorFetchResult(false, [], lastWatermark, $"Path not found: '{target}'.");

        var items = new List<ExternalRecordItem>();
        string? maxWatermark = lastWatermark;

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var ext = Path.GetExtension(file).ToLowerInvariant();
            var fileStamp = File.GetLastWriteTimeUtc(file).ToString("O", CultureInfo.InvariantCulture);

            List<Dictionary<string, string>> rows = ext == ".xlsx"
                ? ReadExcelRows(file, source.QueryOrEndpoint)
                : await ReadCsvRowsAsync(file, ct);

            for (int i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                if (row.Count == 0) continue;

                string? wm = null;
                if (!string.IsNullOrWhiteSpace(source.WatermarkField) && row.TryGetValue(source.WatermarkField.Trim(), out var wmVal))
                    wm = wmVal;
                else
                    wm = fileStamp;

                if (!string.IsNullOrWhiteSpace(lastWatermark) && !string.IsNullOrWhiteSpace(wm)
                    && string.Compare(wm, lastWatermark, StringComparison.OrdinalIgnoreCase) <= 0)
                    continue;

                string extId = !string.IsNullOrWhiteSpace(source.SourceIdField)
                    && row.TryGetValue(source.SourceIdField.Trim(), out var explicitId)
                    && !string.IsNullOrWhiteSpace(explicitId)
                    ? explicitId.Trim()
                    : $"{Path.GetFileName(file)}#row{i + 1}";

                items.Add(new ExternalRecordItem(extId, wm, row));

                if (!string.IsNullOrWhiteSpace(wm) && (string.IsNullOrWhiteSpace(maxWatermark) || string.Compare(wm, maxWatermark, StringComparison.OrdinalIgnoreCase) > 0))
                    maxWatermark = wm;
            }
        }

        return new ConnectorFetchResult(true, items, maxWatermark);
    }

    private static async Task<List<Dictionary<string, string>>> ReadCsvRowsAsync(string path, CancellationToken ct)
    {
        var text = await File.ReadAllTextAsync(path, ct);
        var lines = text.Split('\n')
            .Select(l => l.Trim('\r'))
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(SplitCsvLine)
            .ToList();

        var result = new List<Dictionary<string, string>>();
        if (lines.Count < 2) return result;

        var headers = lines[0].Select((h, idx) => string.IsNullOrWhiteSpace(h) ? $"Column{idx + 1}" : h.Trim()).ToList();
        for (int r = 1; r < lines.Count; r++)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int c = 0; c < headers.Count; c++)
            {
                var val = c < lines[r].Count ? lines[r][c].Trim() : "";
                if (!string.IsNullOrEmpty(val))
                    dict[headers[c]] = val;
            }
            if (dict.Count > 0) result.Add(dict);
        }
        return result;
    }

    private static List<string> SplitCsvLine(string line)
    {
        var cells = new List<string>();
        var sb = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (ch == '"')
            {
                if (quoted && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                else quoted = !quoted;
            }
            else if (ch == ',' && !quoted) { cells.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(ch);
        }
        cells.Add(sb.ToString());
        return cells;
    }

    private static List<Dictionary<string, string>> ReadExcelRows(string path, string? sheetName)
    {
        using var wb = new XLWorkbook(path);
        var ws = !string.IsNullOrWhiteSpace(sheetName) && wb.Worksheets.Contains(sheetName.Trim())
            ? wb.Worksheet(sheetName.Trim())
            : wb.Worksheets.First();

        var used = ws.RangeUsed();
        var result = new List<Dictionary<string, string>>();
        if (used is null) return result;

        int firstRow = used.FirstRow().RowNumber();
        int lastRow = used.LastRow().RowNumber();
        int firstCol = used.FirstColumn().ColumnNumber();
        int lastCol = used.LastColumn().ColumnNumber();

        var headers = new List<string>();
        for (int c = firstCol; c <= lastCol; c++)
        {
            var h = ws.Cell(firstRow, c).GetString().Trim();
            headers.Add(string.IsNullOrWhiteSpace(h) ? $"Column{c}" : h);
        }

        for (int r = firstRow + 1; r <= lastRow; r++)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int c = firstCol; c <= lastCol; c++)
            {
                var val = ws.Cell(r, c).GetFormattedString().Trim();
                if (!string.IsNullOrEmpty(val))
                    dict[headers[c - firstCol]] = val;
            }
            if (dict.Count > 0) result.Add(dict);
        }

        return result;
    }
}

public class RestApiConnector(IHttpClientFactory httpClientFactory) : IDataSourceConnector
{
    public string SourceType => "rest_api";

    public ConnectorCapabilityDto Describe() => new(
        SourceType,
        "External Manufacturing REST API (HTTP/JSON)",
        IsAvailableInEnvironment: true,
        "Connects to external MES/ERP/SCADA REST JSON endpoints with encrypted Bearer, API Key, or Basic auth.",
        MissingDependencyNote: null);

    public async Task<ConnectorTestResult> TestConnectionAsync(ResolvedSourceConnection source, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(source.ConnectionTarget, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
            return new ConnectorTestResult(false, "error", "ConnectionTarget must be a valid http:// or https:// URL.");

        try
        {
            using var req = BuildRequest(uri.ToString(), source);
            var client = httpClientFactory.CreateClient("ExternalSync");
            using var res = await client.SendAsync(req, ct);
            return res.IsSuccessStatusCode
                ? new ConnectorTestResult(true, "connected", $"Endpoint responded HTTP {(int)res.StatusCode}.")
                : new ConnectorTestResult(false, "error", $"Endpoint returned HTTP {(int)res.StatusCode}.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new ConnectorTestResult(false, "error", $"Connection failed: {ex.Message}");
        }
    }

    public async Task<ConnectorFetchResult> FetchIncrementalAsync(ResolvedSourceConnection source, string? lastWatermark, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(source.ConnectionTarget, UriKind.Absolute, out _))
            return new ConnectorFetchResult(false, [], lastWatermark, "Invalid API URL.");

        var url = source.ConnectionTarget.Trim();
        if (!string.IsNullOrWhiteSpace(lastWatermark))
        {
            var param = string.IsNullOrWhiteSpace(source.QueryOrEndpoint) ? "since" : source.QueryOrEndpoint.Trim();
            var sep = url.Contains('?') ? "&" : "?";
            url = $"{url}{sep}{Uri.EscapeDataString(param)}={Uri.EscapeDataString(lastWatermark)}";
        }

        try
        {
            using var req = BuildRequest(url, source);
            var client = httpClientFactory.CreateClient("ExternalSync");
            using var res = await client.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode)
                return new ConnectorFetchResult(false, [], lastWatermark, $"Endpoint returned HTTP {(int)res.StatusCode}.");

            await using var stream = await res.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var arrayEl = ExtractArray(doc.RootElement);
            if (!arrayEl.HasValue)
                return new ConnectorFetchResult(false, [], lastWatermark, "Response JSON does not contain an array or data/records/items array.");

            var items = new List<ExternalRecordItem>();
            string? maxWm = lastWatermark;
            int idx = 0;

            foreach (var obj in arrayEl.Value.EnumerateArray())
            {
                idx++;
                if (obj.ValueKind != JsonValueKind.Object) continue;

                var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in obj.EnumerateObject())
                {
                    var val = prop.Value.ValueKind == JsonValueKind.String
                        ? prop.Value.GetString() ?? ""
                        : prop.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
                            ? ""
                            : prop.Value.GetRawText();
                    if (!string.IsNullOrWhiteSpace(val))
                        fields[prop.Name] = val.Trim();
                }

                string? wm = !string.IsNullOrWhiteSpace(source.WatermarkField) && fields.TryGetValue(source.WatermarkField.Trim(), out var wmVal)
                    ? wmVal
                    : null;

                if (!string.IsNullOrWhiteSpace(lastWatermark) && !string.IsNullOrWhiteSpace(wm)
                    && string.Compare(wm, lastWatermark, StringComparison.OrdinalIgnoreCase) <= 0)
                    continue;

                string extId = !string.IsNullOrWhiteSpace(source.SourceIdField)
                    && fields.TryGetValue(source.SourceIdField.Trim(), out var explicitId)
                    && !string.IsNullOrWhiteSpace(explicitId)
                    ? explicitId
                    : $"api_{idx}";

                items.Add(new ExternalRecordItem(extId, wm, fields));
                if (!string.IsNullOrWhiteSpace(wm) && (string.IsNullOrWhiteSpace(maxWm) || string.Compare(wm, maxWm, StringComparison.OrdinalIgnoreCase) > 0))
                    maxWm = wm;
            }

            return new ConnectorFetchResult(true, items, maxWm);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new ConnectorFetchResult(false, [], lastWatermark, $"Sync request failed: {ex.Message}");
        }
    }

    private static HttpRequestMessage BuildRequest(string url, ResolvedSourceConnection source)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (string.IsNullOrWhiteSpace(source.DecryptedSecret)) return req;

        switch ((source.AuthType ?? "none").Trim().ToLowerInvariant())
        {
            case "bearer":
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", source.DecryptedSecret);
                break;
            case "api_key":
                var hdr = string.IsNullOrWhiteSpace(source.AuthHeaderName) ? "X-API-Key" : source.AuthHeaderName.Trim();
                req.Headers.TryAddWithoutValidation(hdr, source.DecryptedSecret);
                break;
            case "basic":
                var user = source.AuthHeaderName?.Trim() ?? "";
                var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{source.DecryptedSecret}"));
                req.Headers.Authorization = new AuthenticationHeaderValue("Basic", token);
                break;
        }
        return req;
    }

    private static JsonElement? ExtractArray(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array) return root;
        if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in new[] { "data", "records", "items", "results" })
            {
                if (root.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.Array)
                    return prop;
            }
        }
        return null;
    }
}

public class SqliteExternalConnector : IDataSourceConnector
{
    private static readonly Regex SafeTableRegex = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

    public string SourceType => "sqlite";

    public ConnectorCapabilityDto Describe() => new(
        SourceType,
        "External SQLite Database",
        IsAvailableInEnvironment: true,
        "Reads external SQLite database tables incrementally in read-only mode.",
        MissingDependencyNote: null);

    public async Task<ConnectorTestResult> TestConnectionAsync(ResolvedSourceConnection source, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(source.ConnectionTarget) || !File.Exists(source.ConnectionTarget.Trim()))
            return new ConnectorTestResult(false, "error", $"SQLite file not found: '{source.ConnectionTarget}'.");

        if (!TryValidateTableName(source.QueryOrEndpoint, out var table, out var err))
            return new ConnectorTestResult(false, "error", err);

        try
        {
            await using var conn = new SqliteConnection($"Data Source={source.ConnectionTarget.Trim()};Mode=ReadOnly;Pooling=False");
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT COUNT(*) FROM \"{table}\"";
            var count = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
            return new ConnectorTestResult(true, "connected", $"Connected read-only to '{table}' ({count} row(s)).");
        }
        catch (Exception ex)
        {
            return new ConnectorTestResult(false, "error", $"SQLite query failed: {ex.Message}");
        }
    }

    public async Task<ConnectorFetchResult> FetchIncrementalAsync(ResolvedSourceConnection source, string? lastWatermark, CancellationToken ct = default)
    {
        if (!File.Exists(source.ConnectionTarget.Trim()))
            return new ConnectorFetchResult(false, [], lastWatermark, "SQLite database file not found.");

        if (!TryValidateTableName(source.QueryOrEndpoint, out var table, out var err))
            return new ConnectorFetchResult(false, [], lastWatermark, err);

        try
        {
            await using var conn = new SqliteConnection($"Data Source={source.ConnectionTarget.Trim()};Mode=ReadOnly;Pooling=False");
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();

            bool hasWm = !string.IsNullOrWhiteSpace(source.WatermarkField) && SafeTableRegex.IsMatch(source.WatermarkField.Trim());
            if (hasWm && !string.IsNullOrWhiteSpace(lastWatermark))
            {
                cmd.CommandText = $"SELECT * FROM \"{table}\" WHERE \"{source.WatermarkField!.Trim()}\" > @wm ORDER BY \"{source.WatermarkField!.Trim()}\"";
                cmd.Parameters.AddWithValue("@wm", lastWatermark);
            }
            else if (hasWm)
            {
                cmd.CommandText = $"SELECT * FROM \"{table}\" ORDER BY \"{source.WatermarkField!.Trim()}\"";
            }
            else
            {
                cmd.CommandText = $"SELECT * FROM \"{table}\"";
            }

            var items = new List<ExternalRecordItem>();
            string? maxWm = lastWatermark;
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            int idx = 0;

            while (await reader.ReadAsync(ct))
            {
                idx++;
                var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int c = 0; c < reader.FieldCount; c++)
                {
                    if (reader.IsDBNull(c)) continue;
                    var col = reader.GetName(c);
                    var val = Convert.ToString(reader.GetValue(c), CultureInfo.InvariantCulture)?.Trim() ?? "";
                    if (!string.IsNullOrEmpty(val))
                        fields[col] = val;
                }

                string? wm = hasWm && fields.TryGetValue(source.WatermarkField!.Trim(), out var wmVal) ? wmVal : null;
                string extId = !string.IsNullOrWhiteSpace(source.SourceIdField)
                    && fields.TryGetValue(source.SourceIdField.Trim(), out var idVal)
                    ? idVal
                    : $"{table}#{idx}";

                items.Add(new ExternalRecordItem(extId, wm, fields));
                if (!string.IsNullOrWhiteSpace(wm) && (string.IsNullOrWhiteSpace(maxWm) || string.Compare(wm, maxWm, StringComparison.OrdinalIgnoreCase) > 0))
                    maxWm = wm;
            }

            return new ConnectorFetchResult(true, items, maxWm);
        }
        catch (Exception ex)
        {
            return new ConnectorFetchResult(false, [], lastWatermark, $"SQLite sync failed: {ex.Message}");
        }
    }

    private static bool TryValidateTableName(string? tableOrQuery, out string table, out string error)
    {
        table = (tableOrQuery ?? "").Trim();
        if (string.IsNullOrWhiteSpace(table))
        {
            error = "Table name is required in Query/Table field.";
            return false;
        }
        if (!SafeTableRegex.IsMatch(table))
        {
            error = "Table name must be a valid SQLite identifier (letters, digits, underscores).";
            return false;
        }
        error = "";
        return true;
    }
}

public class UnsupportedEnterpriseConnector(string sourceType, string displayName, string description, string missingNote)
    : IDataSourceConnector
{
    public string SourceType => sourceType;

    public ConnectorCapabilityDto Describe() => new(
        sourceType,
        displayName,
        IsAvailableInEnvironment: false,
        description,
        missingNote);

    public Task<ConnectorTestResult> TestConnectionAsync(ResolvedSourceConnection source, CancellationToken ct = default) =>
        Task.FromResult(new ConnectorTestResult(false, "unconfigured_dependency", missingNote));

    public Task<ConnectorFetchResult> FetchIncrementalAsync(ResolvedSourceConnection source, string? lastWatermark, CancellationToken ct = default) =>
        Task.FromResult(new ConnectorFetchResult(false, [], lastWatermark, missingNote));
}
