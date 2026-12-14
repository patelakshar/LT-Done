using System.Text;
using System.Text.Json;
using PDF_AP.Core.Local;
using PDF_AP.Core.Models;
using PDF_AP.Core.Paddle;

namespace PDF_AP.Core.Chandra;

/// <summary>
/// Client for datalab-to/chandra (`chandra_vllm` on :8000/v1 OR Ollama chandra-ocr-2 on :11434/v1):
/// reserved for the hardest pages (handwriting, filled forms/checkboxes, multi-column specs, math).
/// </summary>
public sealed class ChandraClient
{
    private const string OllamaDefaultBaseUrl = "http://127.0.0.1:11434/v1";

    private const string DefaultChandraPrompt =
        "Convert this engineering document page to clean structured HTML/Markdown. " +
        "Preserve all tables with exact rowspan/colspan, render checkboxes as ☑/☐, preserve handwritten notes, and keep exact numbers/units.";

    private readonly HttpClient _http;

    public ChandraClient(HttpClient? httpClient = null)
    {
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(240) };
    }

    public async Task<bool> IsServerOnlineAsync(string serverUrl, CancellationToken ct)
    {
        var (online, _, _) = await ResolveEndpointAsync(serverUrl, "datalab-to/chandra", ct);
        return online;
    }

    public async Task<(bool Online, string ServerUrl, string ModelName)> ResolveEndpointAsync(
        string configuredUrl,
        string configuredModel,
        CancellationToken ct)
    {
        // 1. Check explicit chandra_vllm / OpenAI endpoint first
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMilliseconds(900));
            using var resp = await _http.GetAsync($"{configuredUrl.TrimEnd('/')}/models", cts.Token);
            if (resp.IsSuccessStatusCode)
                return (true, configuredUrl.TrimEnd('/'), configuredModel);
        }
        catch { }

        // 2. Fallback: auto-detect Chandra model inside local Ollama (:11434/v1)
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMilliseconds(900));
            using var resp = await _http.GetAsync($"{OllamaDefaultBaseUrl}/models", cts.Token);
            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
                if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in data.EnumerateArray())
                    {
                        var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(id) &&
                            id.Contains("chandra", StringComparison.OrdinalIgnoreCase))
                        {
                            return (true, OllamaDefaultBaseUrl, id);
                        }
                    }
                }
            }
        }
        catch { }

        return (false, configuredUrl, configuredModel);
    }

    public async Task<PageExtractionResult?> ExtractPageAsync(
        string pdfFilePath,
        int pageNumber,
        ExtractionOptions options,
        CancellationToken ct = default)
    {
        byte[] rawPng = PaddleVlClient.RenderPagePng(pdfFilePath, pageNumber - 1, Math.Clamp(options.ScanRenderDpi, 150, 240));
        // Trim blank margins via OpenCV so Chandra never wastes tokens/time on whitespace
        var crops = OpenCvFastAnalyzer.ExtractInkRegionCrops(rawPng, maxRegions: 1, maxCropEdgePx: 1450);
        byte[] bestPng = crops.Count > 0 ? crops[0].PngBytes : rawPng;
        return await ExtractImageAsync(bestPng, pageNumber, options, ct);
    }

    public async Task<PageExtractionResult?> ExtractImageAsync(
        byte[] pngBytes,
        int pageNumber,
        ExtractionOptions options,
        CancellationToken ct = default)
    {
        var (online, url, modelName) = await ResolveEndpointAsync(options.ChandraServerUrl, options.ChandraModelName, ct);
        if (!online) return null;

        bool isOllama = url.Contains(":11434", StringComparison.OrdinalIgnoreCase);

        try
        {
            string? raw = null;
            if (isOllama)
            {
                // Call Ollama native /api/chat with think:false & num_ctx:8192 so image tokens + output never truncate in <think>!
                string ollamaBase = url.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                    ? url[..^3]
                    : url.TrimEnd('/');
                var ollamaPayload = new
                {
                    model = modelName,
                    stream = false,
                    think = false,
                    options = new
                    {
                        temperature = 0.0,
                        num_ctx = 8192,
                        num_predict = Math.Clamp(options.ChandraMaxTokens, 1024, 4096)
                    },
                    messages = new[]
                    {
                        new
                        {
                            role = "user",
                            content = DefaultChandraPrompt,
                            images = new[] { Convert.ToBase64String(pngBytes) }
                        }
                    }
                };
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{ollamaBase}/api/chat");
                req.Content = new StringContent(JsonSerializer.Serialize(ollamaPayload), Encoding.UTF8, "application/json");
                using var resp = await _http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode) return null;
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (doc.RootElement.TryGetProperty("message", out var msg) &&
                    msg.TryGetProperty("content", out var cnt))
                {
                    raw = cnt.GetString();
                }
            }
            else
            {
                var payload = new
                {
                    model = modelName,
                    temperature = 0.0,
                    max_tokens = options.ChandraMaxTokens,
                    messages = new[]
                    {
                        new
                        {
                            role = "user",
                            content = new object[]
                            {
                                new { type = "image_url", image_url = new { url = "data:image/png;base64," + Convert.ToBase64String(pngBytes) } },
                                new { type = "text", text = DefaultChandraPrompt }
                            }
                        }
                    }
                };
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{url}/chat/completions");
                req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                using var resp = await _http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode) return null;

                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                    return null;
                raw = choices[0].GetProperty("message").GetProperty("content").GetString();
            }

            if (string.IsNullOrWhiteSpace(raw)) return null;

            var (rows, merges, aligned) = StructuredTableParser.ParseAny(raw);
            if (rows.Count == 0) return null;

            return new PageExtractionResult
            {
                PageNumber = pageNumber,
                RouteUsed = $"Chandra ({modelName})",
                TableRows = rows,
                MergedRanges = merges,
                AlignedText = aligned
            };
        }
        catch
        {
            return null;
        }
    }
}
