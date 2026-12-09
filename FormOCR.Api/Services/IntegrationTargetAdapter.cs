using System.Net.Http.Json;

namespace FormOCR.Api.Services;

public record TargetStatusDto(
    bool IsConfigured,
    string TargetName,
    string? EndpointUrl,
    bool RequiresAdapter,
    string Message);

public record IntegrationMappedFieldPayload(
    string OriginalName,
    string TargetName,
    string Value,
    string DataType,
    double? Confidence,
    int Page);

public record IntegrationUnmappedFieldPayload(
    string OriginalName,
    string Value,
    double? Confidence,
    int Page,
    bool Labeled,
    string Reason);

public record IntegrationRecordPayload(
    int FormId,
    string FileName,
    string SourceType,
    DateTime ProcessedAt,
    string PayloadHash,
    List<IntegrationMappedFieldPayload> MappedFields,
    List<IntegrationUnmappedFieldPayload> UnmappedFields);

public record TargetPushResult(bool Success, string? ErrorMessage = null);

public interface IIntegrationTargetAdapter
{
    TargetStatusDto Describe();
    Task<TargetPushResult> PushAsync(IntegrationRecordPayload payload, CancellationToken ct = default);
}

public class ConfiguredHttpTargetAdapter(IConfiguration config, IHttpClientFactory httpClientFactory) : IIntegrationTargetAdapter
{
    public TargetStatusDto Describe()
    {
        var url = config["IntegrationTarget:EndpointUrl"];
        var name = config["IntegrationTarget:Name"];

        if (string.IsNullOrWhiteSpace(url))
        {
            return new TargetStatusDto(
                IsConfigured: false,
                TargetName: "Not Configured",
                EndpointUrl: null,
                RequiresAdapter: true,
                Message: "No external manufacturing dataset, database, or integration endpoint is configured in appsettings (IntegrationTarget:EndpointUrl).");
        }

        return new TargetStatusDto(
            IsConfigured: true,
            TargetName: string.IsNullOrWhiteSpace(name) ? "External Manufacturing API" : name.Trim(),
            EndpointUrl: url.Trim(),
            RequiresAdapter: true,
            Message: $"Connected to configured target endpoint '{url.Trim()}'.");
    }

    public async Task<TargetPushResult> PushAsync(IntegrationRecordPayload payload, CancellationToken ct = default)
    {
        var status = Describe();
        if (!status.IsConfigured || string.IsNullOrWhiteSpace(status.EndpointUrl))
        {
            return new TargetPushResult(
                false,
                "TargetNotConfigured: No external manufacturing dataset or integration API endpoint is configured.");
        }

        try
        {
            var client = httpClientFactory.CreateClient("IntegrationTarget");
            using var res = await client.PostAsJsonAsync(status.EndpointUrl, payload, ct);
            if (res.IsSuccessStatusCode)
                return new TargetPushResult(true);

            var body = await res.Content.ReadAsStringAsync(ct);
            var snippet = body.Length > 200 ? body[..200] : body;
            return new TargetPushResult(false, $"Target HTTP {(int)res.StatusCode}: {snippet}".Trim());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            return new TargetPushResult(false, $"Target connection failed: {ex.Message}");
        }
    }
}
