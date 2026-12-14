using System.Diagnostics;
using System.Text;
using System.Text.Json;
using PDF_AP.Core.Models;
using PDFtoImage;
using SkiaSharp;

namespace PDF_AP.Core.Paddle;

/// <summary>
/// HTTP client for persistent PaddleOCR-VL-1.8-GGUF (`llama-server /v1/chat/completions`),
/// with automatic discovery &amp; launch of local `llama-server` + GGUF weights when present.
/// </summary>
public sealed class PaddleVlClient
{
    private readonly HttpClient _http;
    private static readonly SemaphoreSlim StartGate = new(1, 1);

    public PaddleVlClient(HttpClient? httpClient = null)
    {
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(180) };
    }

    public async Task<bool> TryEnsureLocalServerStartedAsync(string serverUrl, string modelAlias, CancellationToken ct)
    {
        if (await IsServerOnlineAsync(serverUrl, ct)) return true;

        await StartGate.WaitAsync(ct);
        try
        {
            if (await IsServerOnlineAsync(serverUrl, ct)) return true;

            var (serverBin, modelPath, mmprojPath) = DiscoverLocalArtifacts();
            if (serverBin == null || modelPath == null || mmprojPath == null) return false;
            if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var uri)) return false;

            int port = uri.Port > 0 ? uri.Port : 8118;
            var psi = new ProcessStartInfo(serverBin)
            {
                WorkingDirectory = Path.GetDirectoryName(serverBin) ?? Path.GetDirectoryName(modelPath)!,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(modelPath);
            psi.ArgumentList.Add("--mmproj");
            psi.ArgumentList.Add(mmprojPath);
            psi.ArgumentList.Add("--alias");
            psi.ArgumentList.Add(modelAlias);
            psi.ArgumentList.Add("--host");
            psi.ArgumentList.Add("127.0.0.1");
            psi.ArgumentList.Add("--port");
            psi.ArgumentList.Add(port.ToString());
            psi.ArgumentList.Add("--ctx-size");
            psi.ArgumentList.Add("4096");
            psi.ArgumentList.Add("--parallel");
            psi.ArgumentList.Add("2");
            psi.ArgumentList.Add("-ngl");
            psi.ArgumentList.Add("99");

            var proc = Process.Start(psi);
            if (proc == null) return false;
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            for (int i = 0; i < 40; i++)
            {
                if (proc.HasExited) return false;
                if (await IsServerOnlineAsync(serverUrl, ct)) return true;
                await Task.Delay(400, ct);
            }
            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            StartGate.Release();
        }
    }

    private static (string? ServerBin, string? ModelPath, string? MmprojPath) DiscoverLocalArtifacts()
    {
        string exe = OperatingSystem.IsWindows() ? "llama-server.exe" : "llama-server";
        var roots = new List<string>
        {
            Directory.GetCurrentDirectory(),
            AppContext.BaseDirectory,
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..")),
            Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "PdfSolverMvc")),
            Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "..", "PdfSolverMvc")),
            Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "..", "LT3", "PdfSolverMvc")),
            Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "LT3", "PdfSolverMvc"))
        };

        string? serverBin = null, model = null, mmproj = null;
        foreach (var r in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(r)) continue;
            serverBin ??= FindFile(r, exe);
            model ??= FindFile(r, "PaddleOCR-VL-1.8-GGUF.gguf");
            mmproj ??= FindFile(r, "PaddleOCR-VL-1.8-GGUF-mmproj.gguf");
        }
        return (serverBin, model, mmproj);
    }

    private static string? FindFile(string root, string fileName)
    {
        try
        {
            return Directory.EnumerateFiles(root, fileName, SearchOption.AllDirectories).FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    public async Task<bool> IsServerOnlineAsync(string serverUrl, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMilliseconds(900));
            using var resp = await _http.GetAsync($"{serverUrl.TrimEnd('/')}/models", cts.Token);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<PageExtractionResult?> ExtractPageAsync(
        string pdfFilePath,
        int pageNumber,
        ExtractionOptions options,
        string prompt = "Table Recognition:",
        CancellationToken ct = default)
    {
        byte[] pngBytes = RenderPagePng(pdfFilePath, pageNumber - 1, Math.Clamp(options.ScanRenderDpi, 140, 260));
        return await ExtractImageAsync(pngBytes, pageNumber, options, prompt, ct);
    }

    public async Task<PageExtractionResult?> ExtractImageAsync(
        byte[] pngBytes,
        int pageNumber,
        ExtractionOptions options,
        string prompt = "Table Recognition:",
        CancellationToken ct = default)
    {
        var payload = new
        {
            model = options.PaddleVlModelAlias,
            temperature = 0.0,
            max_tokens = options.PaddleVlMaxTokens,
            messages = new[]
            {
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "image_url", image_url = new { url = "data:image/png;base64," + Convert.ToBase64String(pngBytes) } },
                        new { type = "text", text = prompt }
                    }
                }
            }
        };

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{options.PaddleVlServerUrl.TrimEnd('/')}/chat/completions");
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                return null;

            var raw = choices[0].GetProperty("message").GetProperty("content").GetString();
            if (string.IsNullOrWhiteSpace(raw)) return null;

            var (rows, merges, aligned) = StructuredTableParser.ParseAny(raw);
            if (rows.Count == 0) return null;

            return new PageExtractionResult
            {
                PageNumber = pageNumber,
                RouteUsed = "PaddleOCR-VL-1.8",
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

    internal static byte[] RenderPagePng(string pdfPath, int zeroBasedPage, int dpi)
    {
        using var stream = File.OpenRead(pdfPath);
#pragma warning disable CA1416
        using var bmp = Conversion.ToImage(stream, page: new Index(zeroBasedPage), options: new RenderOptions(Dpi: dpi));
#pragma warning restore CA1416
        using var data = bmp.Encode(SKEncodedImageFormat.Png, 92);
        return data.ToArray();
    }
}
