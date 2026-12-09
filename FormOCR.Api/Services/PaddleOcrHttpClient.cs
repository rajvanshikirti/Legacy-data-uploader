using System.Net.Http.Headers;
using System.Text.Json;
using FormOCR.Core;

namespace FormOCR.Api.Services;

public class PaddleOcrHttpClient(HttpClient http) : IDocumentOcrEngine
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public async Task<OcrDocumentResult> RecognizeAsync(Stream content, string fileName, CancellationToken ct = default)
    {
        using var form = new MultipartFormDataContent();
        var file = new StreamContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "file", fileName);

        using var response = await http.PostAsync("/recognize", form, ct);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadFromJsonAsync<OcrDocumentResult>(Json, ct) ?? new OcrDocumentResult();
    }

    public async Task<bool> IsHealthyAsync(CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var response = await http.GetAsync("/health", cts.Token);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }
}

/*
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace FormOCR.Api.Services
{
    public class PaddleOcrHttpClient
    {
        
    }
}
*/