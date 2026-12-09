using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace FormOCR.Api.Services;

/// <summary>
/// Read-only connector for Siemens Opcenter / MES OData v4 or REST JSON endpoints.
/// Strictly issues HTTP GET requests for manufacturing data (never write-back commands).
/// </summary>
public class OpcenterMesConnector(IHttpClientFactory httpClientFactory) : IDataSourceConnector
{
    public string SourceType => "opcenter_mes";

    public ConnectorCapabilityDto Describe() => new(
        SourceType,
        "Siemens Opcenter / MES (Read-Only OData / REST)",
        IsAvailableInEnvironment: false,
        "Read-only OData v4 / REST JSON connector for Siemens Opcenter or compatible MES endpoints.",
        "No live Opcenter / MES server, API URL, or read-only service credentials are configured in this environment.");

    public async Task<ConnectorTestResult> TestConnectionAsync(ResolvedSourceConnection source, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(source.ConnectionTarget)
            || source.ConnectionTarget.Trim().Equals("not-configured", StringComparison.OrdinalIgnoreCase))
        {
            return new ConnectorTestResult(
                false,
                "not_configured",
                "Opcenter / MES connection is Not Configured. Provide an authorized read-only OData/REST URL and credentials.");
        }

        if (!Uri.TryCreate(source.ConnectionTarget.Trim(), UriKind.Absolute, out var baseUri)
            || (baseUri.Scheme != "https" && baseUri.Scheme != "http"))
        {
            return new ConnectorTestResult(false, "error", "Opcenter Base URL must be a valid https:// or http:// URL.");
        }

        try
        {
            var url = BuildResourceUrl(baseUri, source.QueryOrEndpoint, source.WatermarkField, null);
            var token = await ResolveAuthTokenAsync(source, ct);
            using var req = BuildReadOnlyRequest(url, source, token);
            var client = httpClientFactory.CreateClient("ExternalSync");
            using var res = await client.SendAsync(req, ct);

            if (!res.IsSuccessStatusCode)
            {
                return new ConnectorTestResult(false, "error",
                    $"Opcenter endpoint returned HTTP {(int)res.StatusCode} ({res.ReasonPhrase}).");
            }

            var schemeNote = baseUri.Scheme == "http" ? " (Warning: plain HTTP; use HTTPS in production)" : "";
            return new ConnectorTestResult(true, "connected",
                $"Read-only connection verified (HTTP {(int)res.StatusCode}){schemeNote}.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            return new ConnectorTestResult(false, "error", $"Opcenter connection failed: {ex.Message}");
        }
    }

    public async Task<ConnectorFetchResult> FetchIncrementalAsync(
        ResolvedSourceConnection source,
        string? lastWatermark,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(source.ConnectionTarget)
            || !Uri.TryCreate(source.ConnectionTarget.Trim(), UriKind.Absolute, out var baseUri)
            || (baseUri.Scheme != "https" && baseUri.Scheme != "http"))
        {
            return new ConnectorFetchResult(
                false, [], lastWatermark,
                "Opcenter / MES connection is Not Configured or has an invalid Base URL.");
        }

        try
        {
            var url = BuildResourceUrl(baseUri, source.QueryOrEndpoint, source.WatermarkField, lastWatermark);
            var token = await ResolveAuthTokenAsync(source, ct);
            using var req = BuildReadOnlyRequest(url, source, token);
            var client = httpClientFactory.CreateClient("ExternalSync");
            using var res = await client.SendAsync(req, ct);

            if (!res.IsSuccessStatusCode)
            {
                return new ConnectorFetchResult(
                    false, [], lastWatermark,
                    $"Opcenter endpoint returned HTTP {(int)res.StatusCode} ({res.ReasonPhrase}).");
            }

            await using var stream = await res.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var arrayEl = ExtractCollection(doc.RootElement);
            if (!arrayEl.HasValue)
            {
                return new ConnectorFetchResult(
                    false, [], lastWatermark,
                    "Response JSON did not contain an OData 'value' array or JSON array/records/items collection.");
            }

            var items = new List<ExternalRecordItem>();
            string? maxWm = lastWatermark;
            int idx = 0;

            foreach (var obj in arrayEl.Value.EnumerateArray())
            {
                idx++;
                if (obj.ValueKind != JsonValueKind.Object) continue;

                var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                FlattenJsonObject("", obj, fields);
                if (fields.Count == 0) continue;

                string? wm = !string.IsNullOrWhiteSpace(source.WatermarkField)
                    && fields.TryGetValue(source.WatermarkField.Trim(), out var wmVal)
                    ? wmVal
                    : null;

                if (!string.IsNullOrWhiteSpace(lastWatermark) && !string.IsNullOrWhiteSpace(wm)
                    && string.Compare(wm, lastWatermark, StringComparison.OrdinalIgnoreCase) <= 0)
                    continue;

                string extId = ResolveExternalId(fields, source.SourceIdField, idx);
                items.Add(new ExternalRecordItem(extId, wm, fields));

                if (!string.IsNullOrWhiteSpace(wm)
                    && (string.IsNullOrWhiteSpace(maxWm) || string.Compare(wm, maxWm, StringComparison.OrdinalIgnoreCase) > 0))
                    maxWm = wm;
            }

            return new ConnectorFetchResult(true, items, maxWm);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            return new ConnectorFetchResult(false, [], lastWatermark, $"Opcenter read failed: {ex.Message}");
        }
    }

    private async Task<string?> ResolveAuthTokenAsync(ResolvedSourceConnection source, CancellationToken ct)
    {
        var authType = (source.AuthType ?? "none").Trim().ToLowerInvariant();
        if (authType != "oauth2_client_credentials")
            return source.DecryptedSecret;

        // AuthHeaderName holds "TokenUrl|ClientId" for OAuth2 client_credentials
        var parts = (source.AuthHeaderName ?? "").Split('|', 2, StringSplitOptions.TrimEntries);
        if (parts.Length < 2 || !Uri.TryCreate(parts[0], UriKind.Absolute, out var tokenUri))
            throw new InvalidOperationException("OAuth2 client credentials require 'TokenUrl|ClientId' in Auth Header/Client field.");

        if (string.IsNullOrWhiteSpace(source.DecryptedSecret))
            throw new InvalidOperationException("OAuth2 client secret is missing.");

        var client = httpClientFactory.CreateClient("ExternalSync");
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = parts[1],
            ["client_secret"] = source.DecryptedSecret
        });
        using var res = await client.PostAsync(tokenUri, form, ct);
        if (!res.IsSuccessStatusCode)
            throw new InvalidOperationException($"OAuth2 token endpoint returned HTTP {(int)res.StatusCode}.");

        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        if (doc.RootElement.TryGetProperty("access_token", out var tok) && tok.ValueKind == JsonValueKind.String)
            return tok.GetString();

        throw new InvalidOperationException("OAuth2 token response did not include 'access_token'.");
    }

    private static HttpRequestMessage BuildReadOnlyRequest(string url, ResolvedSourceConnection source, string? token)
    {
        // Enforces read-only HTTP GET
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (string.IsNullOrWhiteSpace(token)) return req;

        switch ((source.AuthType ?? "none").Trim().ToLowerInvariant())
        {
            case "bearer":
            case "oauth2_client_credentials":
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                break;
            case "api_key":
                var hdr = string.IsNullOrWhiteSpace(source.AuthHeaderName) ? "X-API-Key" : source.AuthHeaderName.Trim();
                req.Headers.TryAddWithoutValidation(hdr, token);
                break;
            case "basic":
                var user = source.AuthHeaderName?.Trim() ?? "";
                var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{token}"));
                req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
                break;
        }
        return req;
    }

    private static string BuildResourceUrl(Uri baseUri, string? resourcePath, string? watermarkField, string? lastWatermark)
    {
        var baseStr = baseUri.ToString().TrimEnd('/');
        var path = (resourcePath ?? "").Trim().TrimStart('/');
        var url = string.IsNullOrWhiteSpace(path) ? baseStr : $"{baseStr}/{path}";

        if (!string.IsNullOrWhiteSpace(lastWatermark))
        {
            var sep = url.Contains('?') ? "&" : "?";
            if (!string.IsNullOrWhiteSpace(watermarkField))
            {
                // OData-friendly $filter if resource looks like OData or query doesn't already specify since
                var escapedWm = lastWatermark.Replace("'", "''");
                url = $"{url}{sep}$filter={Uri.EscapeDataString($"{watermarkField.Trim()} gt '{escapedWm}'")}";
            }
            else
            {
                url = $"{url}{sep}since={Uri.EscapeDataString(lastWatermark)}";
            }
        }
        return url;
    }

    private static JsonElement? ExtractCollection(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array) return root;
        if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in new[] { "value", "data", "records", "items", "results" })
            {
                if (root.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.Array)
                    return prop;
            }
        }
        return null;
    }

    private static void FlattenJsonObject(string prefix, JsonElement obj, Dictionary<string, string> target)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Name.StartsWith("@odata.", StringComparison.OrdinalIgnoreCase))
                continue;

            var key = string.IsNullOrEmpty(prefix) ? prop.Name : $"{prefix}.{prop.Name}";
            switch (prop.Value.ValueKind)
            {
                case JsonValueKind.Object:
                    FlattenJsonObject(key, prop.Value, target);
                    break;
                case JsonValueKind.Array:
                    target[key] = prop.Value.GetRawText();
                    break;
                case JsonValueKind.String:
                    var s = prop.Value.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(s)) target[key] = s;
                    break;
                case JsonValueKind.Null:
                case JsonValueKind.Undefined:
                    break;
                default:
                    target[key] = prop.Value.GetRawText();
                    break;
            }
        }
    }

    private static string ResolveExternalId(Dictionary<string, string> fields, string? configuredField, int rowIndex)
    {
        if (!string.IsNullOrWhiteSpace(configuredField) && fields.TryGetValue(configuredField.Trim(), out var v) && !string.IsNullOrWhiteSpace(v))
            return v;

        foreach (var fallback in new[] { "NId", "Id", "OrderId", "WorkOrderId", "EquipmentId", "RecordId" })
        {
            if (fields.TryGetValue(fallback, out var fv) && !string.IsNullOrWhiteSpace(fv))
                return fv;
        }
        return $"opcenter_{rowIndex}";
    }
}
